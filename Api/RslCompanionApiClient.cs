using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using RslCompanionUploader.Auth;

namespace RslCompanionUploader.Api;

/// <summary>
/// Thin client over the RaidTools API. Automatically refreshes the Firebase ID token before each
/// call when it is close to expiry, and attaches it as a Bearer header.
/// </summary>
public sealed class RslCompanionApiClient
{
    private readonly HttpClient _http;
    private readonly AppConfig _config;
    private readonly FirebaseAuthClient _auth;

    /// <summary>
    /// The live session, or <c>null</c> when signed out. Replaced in place whenever the token is
    /// refreshed. The app now opens its main window before authenticating (the user signs in from the
    /// top bar), so the client must exist without a session.
    /// </summary>
    public AuthSession? Session { get; private set; }

    /// <summary>Whether a session is present. Callers must not hit the API endpoints when false.</summary>
    public bool IsAuthenticated => Session is not null;

    public RslCompanionApiClient(HttpClient http, AppConfig config, FirebaseAuthClient auth, AuthSession? session)
    {
        _http = http;
        _config = config;
        _auth = auth;
        Session = session;
    }

    /// <summary>Adopts a freshly obtained session (from the browser sign-in handoff).</summary>
    public void SignIn(AuthSession session) => Session = session;

    /// <summary>Drops the session; subsequent API calls throw until <see cref="SignIn"/> is called.</summary>
    public void SignOut() => Session = null;

    /// <summary>
    /// Raised, on whatever thread made the call, when Firebase refuses to renew <paramref name="ended"/>
    /// for good (<see cref="FirebaseAuthClient.IsSessionEnded"/>): most often because the user signed
    /// out on the website, which revokes every session of that user, this one included. The session
    /// is left in place: the subscriber owns signing out, and checks it is still the live one.
    /// </summary>
    public event Action<AuthSession>? SessionEnded;

    private async Task<AuthSession> ValidSessionAsync(CancellationToken ct)
    {
        var session = Session ?? throw new InvalidOperationException("Not signed in.");
        if (!session.IsExpiringSoon) return session;
        try
        {
            Session = session = await _auth.RefreshAsync(session, ct);
            return session;
        }
        catch (FirebaseAuthException ex) when (FirebaseAuthClient.IsSessionEnded(ex.Code))
        {
            SessionEnded?.Invoke(session);
            throw new SessionEndedException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Every authenticated call goes to the <b>session's</b> API (<see cref="AuthSession.Target"/>) —
    /// dev or prod, whichever minted the handoff code — so a Bearer token only ever travels back to
    /// the environment that issued it. Server-relative paths only: absolute URLs used to be passed
    /// through untouched, which no caller used and which is exactly how a token would leave its API.
    /// </summary>
    private async Task<HttpRequestMessage> BuildRequestAsync(HttpMethod method, string path, CancellationToken ct)
    {
        if (!path.StartsWith('/'))
            throw new ArgumentException("Expected a server-relative path.", nameof(path));
        var session = await ValidSessionAsync(ct);
        var req = new HttpRequestMessage(method, $"{session.Target.ApiBaseUrl}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.IdToken);
        return req;
    }

    /// <summary>
    /// Whether RaidTools' resolved feature flags (global ▸ group ▸ user, <c>GET /api/features/effective</c>)
    /// have <paramref name="key"/> on for this user on the session's server. An absent key is off:
    /// every key this app asks about is dark by default. Any failure is "off" too — it decides only
    /// whether a menu item is shown, and the server enforces what the item leads to.
    /// </summary>
    public async Task<bool> IsFeatureOnAsync(string key, CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Get, "/api/features/effective", ct);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("effective", out var eff)
                && eff.ValueKind == System.Text.Json.JsonValueKind.Object
                && eff.TryGetProperty(key, out var on)
                && on.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Fetches the accounts linked to the signed-in user (dropdown source).</summary>
    public async Task<List<AccountSummary>> GetAccountsAsync(CancellationToken ct = default)
    {
        using var req = await BuildRequestAsync(HttpMethod.Get, "/api/accounts", ct);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var accounts = await resp.Content.ReadFromJsonAsync<List<AccountSummary>>(cancellationToken: ct);
        return accounts ?? new List<AccountSummary>();
    }

    /// <summary>
    /// Deletes one of the signed-in user's own game accounts from RSL Companion
    /// (<c>DELETE /api/accounts/{id}?syncMethod=</c>, the call the website's dashboard makes).
    /// <paramref name="syncMethod"/> scopes it to this uploader's import, so the same game account
    /// imported from another source keeps its snapshot. The server filters by the caller's uid, so
    /// this can only ever reach the signed-in user's own accounts. A 404 means it is already gone,
    /// which is the outcome asked for.
    /// </summary>
    public async Task<UploadResult> DeleteAccountAsync(int userId, string syncMethod, CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Delete,
                $"/api/accounts/{userId}?syncMethod={Uri.EscapeDataString(syncMethod)}", ct);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotFound)
                return UploadResult.Ok("Game account removed from your RSL Companion profile.", $"{(int)resp.StatusCode} {resp.ReasonPhrase}");

            var body = await resp.Content.ReadAsStringAsync(ct);
            return UploadResult.Fail(ServerMessage(body) ?? "RSL Companion couldn't remove that game account. Please try again in a moment.",
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return UploadResult.Fail("Couldn't reach RSL Companion to remove that game account. Check your connection and try again.",
                ex.Message);
        }
    }

    /// <summary>
    /// Unlinks an account somebody else shared with the signed-in user (<c>DELETE
    /// /api/shared-accounts/{id}</c>): drops only this user's pin. The owner's data, plans and
    /// sharing are untouched. A 404 means there was no pin left to drop, which is the outcome asked for.
    /// </summary>
    public async Task<UploadResult> UnlinkSharedAccountAsync(int userId, CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Delete, $"/api/shared-accounts/{userId}", ct);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotFound)
                return UploadResult.Ok("Game account unlinked from your RSL Companion profile.", $"{(int)resp.StatusCode} {resp.ReasonPhrase}");

            var body = await resp.Content.ReadAsStringAsync(ct);
            return UploadResult.Fail(ServerMessage(body) ?? "RSL Companion couldn't unlink that game account. Please try again in a moment.",
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return UploadResult.Fail("Couldn't reach RSL Companion to unlink that game account. Check your connection and try again.",
                ex.Message);
        }
    }

    /// <summary>
    /// Sets or updates the private display alias for an owned game account
    /// (<c>PUT /api/accounts/{id}/name-privacy</c>). The server stores the alias, rewrites active
    /// snapshots, shares and feedback, and deletes older backups carrying the original name.
    /// </summary>
    public async Task<UploadResult> SetAccountAliasAsync(int userId, string alias, CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Put, $"/api/accounts/{userId}/name-privacy", ct);
            req.Content = JsonContent.Create(new { alias });
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
                return UploadResult.Ok(ServerMessage(body) ?? $"Account alias updated to \"{alias}\".",
                    $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return UploadResult.Fail("Account aliases aren't available on this server yet.",
                    $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");

            return UploadResult.Fail(ServerMessage(body) ?? "RSL Companion couldn't save that alias right now.",
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return UploadResult.Fail("Couldn't reach RSL Companion to save that alias.", ex.Message);
        }
    }

    /// <summary>
    /// Turns off private-name substitution for an owned game account
    /// (<c>DELETE /api/accounts/{id}/name-privacy</c>). The displayed name stays until the next
    /// upload restores the original in-game name.
    /// </summary>
    public async Task<UploadResult> ClearAccountAliasAsync(int userId, CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Delete, $"/api/accounts/{userId}/name-privacy", ct);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
                return UploadResult.Ok(ServerMessage(body) ?? "Account alias turned off — the next upload restores the in-game name.",
                    $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return UploadResult.Fail("Account aliases aren't available on this server yet.",
                    $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");

            return UploadResult.Fail(ServerMessage(body) ?? "RSL Companion couldn't turn off that alias right now.",
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return UploadResult.Fail("Couldn't reach RSL Companion to turn off that alias.", ex.Message);
        }
    }

    /// <summary>
    /// Sharing settings for every account the signed-in user owns, keyed by in-game id. Null when the
    /// server can't say — an anonymous session (sharing is registered-users-only, 403), a server that
    /// predates sharing, or no network — so the caller shows no sharing state rather than "not shared".
    /// </summary>
    public async Task<Dictionary<int, AccountSharing>?> GetSharingSettingsAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Get, "/api/shared-accounts/settings", ct);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var settings = await resp.Content.ReadFromJsonAsync<List<AccountSharing>>(cancellationToken: ct);
            return settings?
                .GroupBy(s => s.AccountId)
                .ToDictionary(g => g.Key, g => g.First());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether another RSL Companion profile holds game account <paramref name="userId"/>, and whether
    /// it can be moved to this one now (<c>GET /api/accounts/{id}/holder</c>). The uploader asks before
    /// uploading so the user decides whether to move it. Null when the server can't say (an older
    /// server, a rate limit, no network): the caller then uploads without moving, which is always safe,
    /// because the server never moves an account unless the upload says <c>move=true</c>.
    /// </summary>
    public async Task<AccountHolder?> GetHolderAsync(int userId, CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Get, $"/api/accounts/{userId}/holder", ct);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<AccountHolder>(cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// POSTs a fully-formed <c>ConsolidatedProfile</c> JSON (produced by the extraction engine) to
    /// the parser sync endpoint. The profile carries its own in-game <c>accountId</c>, so the server
    /// routes it without a selected account. The Firebase ID token is still attached as a Bearer.
    ///
    /// <para><paramref name="move"/> is the user's consent to move a game account another profile
    /// holds into theirs (RaidTools: one record per game account). Without it, such an upload updates
    /// the other profile's copy and the account stays theirs.</para>
    /// </summary>
    public async Task<UploadResult> UploadConsolidatedAsync(string consolidatedJson, bool move = false, CancellationToken ct = default)
    {
        var endpoint = _config.SyncConsolidatedEndpoint + (move ? "?move=true" : "");
        var server = Session?.Target.ApiBaseUrl ?? "";
        bool gzip = !PlainUploadServers.ContainsKey(server);

        var (resp, body, sent) = await PostConsolidatedAsync(endpoint, consolidatedJson, gzip, ct);
        if (gzip && CouldNotReadBody(resp))
        {
            // A server that cannot decompress yet answers the gzip body the way it answers malformed JSON.
            // Send the same payload plain, and keep sending plain to that server for this session.
            PlainUploadServers[server] = 0;
            resp.Dispose();
            (resp, body, sent) = await PostConsolidatedAsync(endpoint, consolidatedJson, gzip: false, ct);
            sent += " (the server didn't accept gzip, so it was resent uncompressed)";
        }
        using var _ = resp;

        // A 404 is called out separately because it means something different from a failure: the
        // endpoint isn't deployed, which is a server-side state the user can do nothing about and
        // must not read as "your export is broken".
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return UploadResult.Fail(
                "RSL Companion isn't accepting uploads at the moment — nothing is wrong on your side. "
              + "Please try again later. If it's still happening after a while, use Actions → Check for "
              + "updates: a newer version of this app may be sending to a route this one doesn't know.",
                $"404 from {endpoint}, {sent}: {Trim(body)}");

        // 403 is a decision about this account on this server (dev without Extractor access), not a
        // fault — so it says who to ask, and is marked so the caller does not count it towards the
        // "maybe you're out of date" check that a run of rejections triggers.
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            return UploadResult.Fail(
                ServerMessage(body)
                ?? $"Your RSL Companion profile isn't allowed to upload to {Session!.Target.ApiHost}. Ask an RSL Companion admin for access.",
                $"403 from {endpoint}, {sent}: {Trim(body)}") with { Forbidden = true };

        // A 429 is one of two different things, and only the body tells them apart.
        // - The daily upload limit for this game account (RaidTools UploadLimitSettings) answers with
        //   {message, code: "upload-limit", resetsAt}. A decision, not a fault: the server's message
        //   says when it opens again.
        // - Anything else is the API's request-rate limiter (120 a minute per signed-in user, shared
        //   with the website in any browser tab), which answers with an empty body. It clears within
        //   a minute. Calling it the daily limit told a player they were locked out until midnight
        //   when the website had just reloaded a dozen times (2026-11-24).
        // Both are kept out of the out-of-date check.
        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            return ErrorCode(body) == "upload-limit"
                ? UploadResult.Fail(
                    ServerMessage(body)
                    ?? "This game account has reached its daily upload limit on RSL Companion and can be updated again after 00:00 UTC.",
                    $"429 from {endpoint}, {sent}: {Trim(body)}") with { LimitReached = true }
                : UploadResult.Fail(
                    "RSL Companion is getting too many requests from your RSL Companion profile right now, so it didn't take "
                  + "this update; it will accept it again in about a minute.",
                    $"429 (rate limit) from {endpoint}, {sent}: {Trim(body)}") with { Throttled = true };

        // 409 is RSL Companion keeping one record per game account: this account is in another
        // profile and the export doesn't match it, it was moved out of this profile (and this upload
        // didn't ask to take it back), or it is mid-move. The server's sentence says which. A decision, like 403, so it is kept out of the
        // out-of-date check. RaidTools docs/account-migration.md.
        if (resp.StatusCode == HttpStatusCode.Conflict)
            return UploadResult.Fail(
                ServerMessage(body)
                ?? "RSL Companion didn't take this update because this game account is in another profile.",
                $"409 from {endpoint}, {sent}: {Trim(body)}") with { Forbidden = true };

        if (!resp.IsSuccessStatusCode)
            return UploadResult.Fail(
                "RSL Companion couldn't accept your data. Please try again in a few minutes. If it "
              + "keeps being rejected, use Actions → Check for updates — a rejection that doesn't clear "
              + "on its own is usually this app sending something the server has moved on from.",
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}, {sent}: {Trim(body)}");

        // An upload of an account another profile held either moved it here (the user agreed, and
        // the previous owner can take it back until the deadline, by uploading it with this app),
        // took back an account moved away from this profile, or updated that profile's copy.
        var movedUntil = MigrationDeadline(body);
        return UploadResult.Ok(
            movedUntil is DateTimeOffset until
                ? $"Done — this game account moved into your RSL Companion profile from another RSL Companion profile, which can take it back until {until.ToLocalTime():d MMM yyyy, HH:mm} only by updating it with this app."
                : Flag(body, "reclaimed")
                    ? "Done — this game account is back in your RSL Companion profile, and the other RSL Companion profile's copy was deleted."
                : Flag(body, "updatedAnotherProfile")
                    ? "Done — this game account's copy in another RSL Companion profile was updated, and it stays in that profile."
                    : "Done — this game account is up to date in your RSL Companion profile.",
            $"{(int)resp.StatusCode} {resp.ReasonPhrase}, {sent}: {Trim(body)}");
    }

    /// <summary>True when an upload response says it updated another profile's copy (<c>updatedAnotherProfile</c>).</summary>
    internal static bool UpdatedAnotherProfile(string body) => Flag(body, "updatedAnotherProfile");

    /// <summary>True when an upload response says it took a moved-away account back (<c>reclaimed</c>).</summary>
    internal static bool Reclaimed(string body) => Flag(body, "reclaimed");

    /// <summary>True when the upload response's top-level <paramref name="name"/> is <c>true</c>.</summary>
    private static bool Flag(string body, string name)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var u)
                && u.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>The <c>migration.deletableFrom</c> of an upload response, when the upload opened a move.</summary>
    internal static DateTimeOffset? MigrationDeadline(string body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("migration", out var m)
                && m.ValueKind == System.Text.Json.JsonValueKind.Object
                && m.TryGetProperty("deletableFrom", out var d)
                && d.TryGetDateTimeOffset(out var until)
                    ? until
                    : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Servers (API base URLs) that could not read a gzip upload this session. Their uploads go plain until
    /// the app restarts, so a server that hasn't deployed request decompression costs one extra round trip
    /// per session, not one per upload.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> PlainUploadServers = new();

    /// <summary>
    /// Posts the payload, gzip-compressed when <paramref name="gzip"/> (1.48+). A consolidated export is
    /// ~6 MB of JSON and ~0.4 MB gzipped (measured 2026-10-09: 6,156 KB → 363 KB), so on a slow uplink the
    /// upload goes from the slowest step of an update to a short one. RaidTools decompresses it before
    /// the controller reads the body (<c>docs/raidtools-gzip-uploads.md</c>). Returns the response, its
    /// body, and how it was sent, for the diagnostic line.
    /// </summary>
    private async Task<(HttpResponseMessage Response, string Body, string Sent)> PostConsolidatedAsync(
        string endpoint, string json, bool gzip, CancellationToken ct)
    {
        using var req = await BuildRequestAsync(HttpMethod.Post, endpoint, ct);
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        string sent;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (gzip)
        {
            byte[] packed = Gzip(utf8);
            long gzipMs = clock.ElapsedMilliseconds;
            var content = new ByteArrayContent(packed);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            content.Headers.ContentEncoding.Add("gzip");
            req.Content = content;
            sent = $"sent gzip, {packed.Length / 1024:N0} KB of {utf8.Length / 1024:N0} KB (compressed in {gzipMs:N0} ms)";
        }
        else
        {
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            sent = $"sent uncompressed, {utf8.Length / 1024:N0} KB";
        }

        clock.Restart();
        var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        // Covers the transfer and the server's import together; the server does not report its share.
        sent += $", answered in {clock.ElapsedMilliseconds:N0} ms";
        return (resp, body, sent);
    }

    internal static byte[] Gzip(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(data);
        return ms.ToArray();
    }

    /// <summary>
    /// Whether the server answered as one that could not read the body at all: 415, or ASP.NET's own
    /// model-binding 400, which is <c>application/problem+json</c>. The import's own refusals are 400s
    /// with a plain JSON <c>{message}</c>, so they are never mistaken for this and never resent.
    /// </summary>
    internal static bool CouldNotReadBody(HttpResponseMessage resp)
        => resp.StatusCode == HttpStatusCode.UnsupportedMediaType
        || (resp.StatusCode == HttpStatusCode.BadRequest
            && resp.Content.Headers.ContentType?.MediaType == "application/problem+json");

    /// <summary>
    /// Asks the server whether it has a memory map for <paramref name="gameAssemblyHash"/> — the game
    /// build the user is running, which this release predates. A 404 is the normal "not published
    /// yet" answer, not a failure, so it is a distinct outcome rather than an exception.
    ///
    /// Returns the response body verbatim; parsing it is the caller's job, because the offsets blob
    /// inside is the extraction engine's catalog entry and only the engine defines its shape.
    /// Contract: <c>docs/build-certification-schema.md</c> / <c>.json</c>.
    /// </summary>
    public async Task<CertificationResult> GetCertifiedBuildAsync(
        string gameAssemblyHash, string? gameVersion, string uploaderVersion, CancellationToken ct = default)
    {
        var path = $"{_config.BuildCertificationEndpoint}/{Uri.EscapeDataString(gameAssemblyHash)}" +
                   $"?uploaderVersion={Uri.EscapeDataString(uploaderVersion)}" +
                   (string.IsNullOrWhiteSpace(gameVersion) ? "" : $"&gameVersion={Uri.EscapeDataString(gameVersion)}");

        using var req = await BuildRequestAsync(HttpMethod.Get, path, ct);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode == HttpStatusCode.NotFound)
            return CertificationResult.NotPublished();

        if (!resp.IsSuccessStatusCode)
            return CertificationResult.Fail($"Compatibility check failed ({(int)resp.StatusCode} {resp.ReasonPhrase}). {Trim(body)}");

        return CertificationResult.Found(body);
    }

    /// <summary>
    /// Admins only: publishes this PC's memory map for a game build, so every player on it gets the map
    /// from <c>GET /api/extractor/offsets/{hash}</c> instead of a local calibration scan. The server
    /// checks the entry names the same build and strips session-local addresses again.
    /// Returns null on success, else the reason in one sentence.
    /// </summary>
    public async Task<string?> PublishBuildMapAsync(string gameAssemblyHash, string offsetsJson, CancellationToken ct = default)
    {
        using var req = await BuildRequestAsync(HttpMethod.Put, $"/api/admin/extractor-offsets/{Uri.EscapeDataString(gameAssemblyHash)}", ct);
        req.Content = new StringContent($"{{\"offsets\":{offsetsJson}}}", System.Text.Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return null;
        var body = await resp.Content.ReadAsStringAsync(ct);
        return resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Your RSL Companion profile can't publish memory maps.",
            HttpStatusCode.NotFound => "This server doesn't accept memory maps yet.",
            _ => $"Publishing failed ({(int)resp.StatusCode} {resp.ReasonPhrase}). {Trim(body)}",
        };
    }

    /// <summary>
    /// Fetches the champion base-stat catalog RSL Companion currently publishes, so
    /// <c>heroes[].baseStats</c> can follow a game rebalance without shipping a build.
    ///
    /// <para>Returns the body verbatim; validating and installing it is
    /// <see cref="HeroBaseStatsUpdate"/>'s job, because the shape is the extraction engine's and only
    /// the engine defines it. A 404 is the normal answer while nothing serves this endpoint yet, so it
    /// is a distinct outcome rather than a failure.</para>
    ///
    /// <para>Sends the <c>generatedAt</c> this PC already holds as <c>since</c>, so a server that
    /// wants to can answer 304/404 rather than shipping 2.2 MB the client would then discard. The
    /// client re-checks anyway — the parameter is an optimisation, never the guard.</para>
    /// </summary>
    public async Task<CertificationResult> GetHeroBaseStatsAsync(
        DateTimeOffset? since, CancellationToken ct = default)
    {
        var path = _config.HeroBaseStatsEndpoint +
                   (since is { } s ? $"?since={Uri.EscapeDataString(s.UtcDateTime.ToString("O"))}" : "");

        using var req = await BuildRequestAsync(HttpMethod.Get, path, ct);
        using var resp = await _http.SendAsync(req, ct);

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotModified)
            return CertificationResult.NotPublished();

        if (!resp.IsSuccessStatusCode)
            return CertificationResult.Fail(
                $"Base-stat catalog lookup failed ({(int)resp.StatusCode} {resp.ReasonPhrase}).");

        return CertificationResult.Found(await resp.Content.ReadAsStringAsync(ct));
    }

    /// <summary>
    /// Ends the session server-side: the API blacklists the ID token we present and asks Firebase to
    /// revoke the user's refresh tokens, so the copy saved on this disk stops working immediately
    /// rather than whenever it happens to be noticed.
    ///
    /// <para><b>Firebase revocation is per-user, not per-device.</b> There is no way to revoke just
    /// this install's token, so this also signs the user out of their browser. That is why it backs
    /// an explicit "sign out everywhere" and never a plain sign-out.</para>
    ///
    /// <para>Best-effort by design: a failure here must not strand the user in a signed-in UI, so the
    /// caller clears local state regardless and this reports only whether the server agreed.</para>
    /// </summary>
    public async Task<bool> RevokeSessionAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Post, _config.LogoutEndpoint, ct);
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false; // offline, or the token already expired — local sign-out still proceeds
        }
    }

    /// <summary>
    /// Sends feedback about this app to RSL Companion's existing <c>POST /api/feedback</c> — the same
    /// inbox the website's feedback form writes to. <paramref name="source"/> lands in its
    /// <c>pageUrl</c> field, which is how an uploader report is told apart from a website one there.
    /// The server takes 5–2000 characters and a category of <c>bug</c>, <c>feature</c> or
    /// <c>general</c>; the caller is expected to have trimmed to that already.
    ///
    /// <para><paramref name="log"/> travels in its own field, not appended to the message, so it
    /// is not squeezed under the message cap (the server keeps up to 400k characters of it).
    /// <paramref name="context"/> is what this install says about itself — versions, the game
    /// account being played, OS — so a report can be traced to the player and build it came from.
    /// A server older than that field ignores both rather than failing.</para>
    /// </summary>
    public async Task<UploadResult> SubmitFeedbackAsync(string category, string message, string source,
        string? log = null, object? context = null, CancellationToken ct = default)
    {
        try
        {
            using var req = await BuildRequestAsync(HttpMethod.Post, _config.FeedbackEndpoint, ct);
            req.Content = JsonContent.Create(new { category, message, pageUrl = source, log, context });
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
                return UploadResult.Ok("Thanks — your feedback was sent.");

            var body = await resp.Content.ReadAsStringAsync(ct);
            return UploadResult.Fail("RSL Companion couldn't accept that feedback. Please try again in a moment.",
                $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {Trim(body)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return UploadResult.Fail("Couldn't reach RSL Companion to send your feedback. Check your connection and try again.",
                ex.Message);
        }
    }

    /// <summary>
    /// Posts one opt-in error report (<c>POST /api/extractor/errors</c>) to the session's own API and
    /// returns the HTTP status, or 0 when there is no session to send it with. Interpreting the status
    /// is <see cref="ErrorReports.SendAsync"/>'s job; this only carries the body. Network failures throw,
    /// and the caller swallows them.
    /// </summary>
    public async Task<int> SendErrorReportAsync(ErrorReport report, CancellationToken ct = default)
    {
        if (Session is null) return 0;
        using var req = await BuildRequestAsync(HttpMethod.Post, _config.ErrorReportsEndpoint, ct);
        req.Content = JsonContent.Create(report);
        using var resp = await _http.SendAsync(req, ct);
        return (int)resp.StatusCode;
    }

    private static string Trim(string s) => s.Length > 500 ? s[..500] + "…" : s;

    /// <summary>The <c>message</c> of a RaidTools error body, when there is one worth showing.</summary>
    internal static string? ServerMessage(string body)
        => StringProperty(body, "message") is { Length: <= 500 } text ? text : null;

    /// <summary>The <c>code</c> of a RaidTools error body (e.g. <c>upload-limit</c>), or null.</summary>
    internal static string? ErrorCode(string body) => StringProperty(body, "code");

    private static string? StringProperty(string body, string name)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var m)
                && m.ValueKind == System.Text.Json.JsonValueKind.String
                && m.GetString() is { Length: > 0 } text
                    ? text
                    : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The outcome of a sync. <paramref name="Message"/> is what the user is told; <paramref name="Detail"/>
/// is the status line and response body behind it, which belongs in the activity log's diagnostic
/// level rather than in front of a player who only wants to know whether it worked.
/// </summary>
public readonly record struct UploadResult(bool Success, string Message, string? Detail = null)
{
    public static UploadResult Ok(string message, string? detail = null) => new(true, message, detail);
    public static UploadResult Fail(string message, string? detail = null) => new(false, message, detail);

    /// <summary>
    /// The server refused this account (403, or a 409 about who holds the game account), which
    /// retrying or updating will not change. It is kept
    /// apart from other failures so a refusal never triggers the "you may be out of date" check.
    /// </summary>
    public bool Forbidden { get; init; }

    /// <summary>
    /// The account used up its uploads for the day (429). Also kept out of the out-of-date check:
    /// an update would not change it, only the next UTC day does.
    /// </summary>
    public bool LimitReached { get; init; }

    /// <summary>
    /// The API's request-rate limiter refused the call (a 429 that is not the daily limit). It clears
    /// within a minute, and is not a sign of an out-of-date uploader either.
    /// </summary>
    public bool Throttled { get; init; }
}

/// <summary>
/// Who holds a game account on RSL Companion, from <c>GET /api/accounts/{id}/holder</c>. It names
/// nobody: only whether another profile holds it and whether it can be moved to this one now.
/// </summary>
/// <summary>
/// <c>GET /api/accounts/{id}/holder</c>. <see cref="CanReclaim"/>: the account was moved out of this
/// profile and can still be taken back, until <see cref="ReclaimableUntil"/>, by uploading it with
/// <c>move=true</c>. Servers before reclaim-by-upload don't send it, and it reads false.
/// </summary>
public sealed record AccountHolder(
    [property: System.Text.Json.Serialization.JsonPropertyName("heldElsewhere")] bool HeldElsewhere,
    [property: System.Text.Json.Serialization.JsonPropertyName("canMove")] bool CanMove,
    [property: System.Text.Json.Serialization.JsonPropertyName("canReclaim")] bool CanReclaim = false,
    [property: System.Text.Json.Serialization.JsonPropertyName("reclaimableUntil")] DateTimeOffset? ReclaimableUntil = null);

public enum CertificationStatus
{
    /// <summary>The server published a mapping for this build.</summary>
    Found,
    /// <summary>No mapping yet — the expected answer for a game update we haven't mapped.</summary>
    NotPublished,
    /// <summary>The lookup itself failed (offline, server error).</summary>
    Failed,
}

public readonly record struct CertificationResult(CertificationStatus Status, string? Body, string? Error)
{
    public static CertificationResult Found(string body) => new(CertificationStatus.Found, body, null);
    public static CertificationResult NotPublished() => new(CertificationStatus.NotPublished, null, null);
    public static CertificationResult Fail(string error) => new(CertificationStatus.Failed, null, error);
}
