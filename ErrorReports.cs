using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RslCompanionUploader;

/// <summary>
/// One error report, exactly the body of <c>POST /api/extractor/errors</c> (RaidTools brief
/// <c>docs/extractor-error-reports-brief.md</c>). Build it with <see cref="ErrorReports.Create"/>, which
/// scrubs and caps every free-text field; nothing else should construct one.
///
/// <para>It carries the app and game versions and the technical error, and never account data: no
/// account id or name, nothing read from game memory, no part of the export, no email or token.</para>
/// </summary>
public sealed record ErrorReport(
    [property: JsonPropertyName("uploaderVersion")] string UploaderVersion,
    [property: JsonPropertyName("gameVersion")] string? GameVersion,
    [property: JsonPropertyName("gameBuildHash")] string? GameBuildHash,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("errorCode")] string ErrorCode,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("stack")] string? Stack,
    [property: JsonPropertyName("os")] string Os,
    [property: JsonPropertyName("occurredAt")] DateTimeOffset OccurredAt);

/// <summary>What became of one report. Only <see cref="Sent"/> reached the server's log.</summary>
public enum ErrorReportOutcome
{
    /// <summary>202: logged.</summary>
    Sent,
    /// <summary>Not sent: the same error was already reported, or offered, this session.</summary>
    Duplicate,
    /// <summary>Not sent: this session already sent its <see cref="ErrorReports.MaxPerSession"/>.</summary>
    CapReached,
    /// <summary>Not sent: this API answered 404 earlier, so it has no endpoint yet.</summary>
    Unavailable,
    /// <summary>The server refused it (400, 401, 413, 429, anything else) or it never arrived. Dropped quietly.</summary>
    Dropped,
}

/// <summary>
/// The opt-in error reports: the scrubbing, the per-session limits and the send. Consent is not
/// decided here: <c>MainForm</c> asks, and calls <see cref="SendAsync"/> only once the user has agreed.
///
/// <para>Rules, from the brief:</para>
/// <list type="bullet">
///   <item><description>One report per distinct error per session, and at most
///   <see cref="MaxPerSession"/>. <see cref="Admit"/> spends the error's one chance, so an error the
///   user declined is not offered again this session either.</description></item>
///   <item><description>A <c>404</c> means the endpoint is not live on that API yet: nothing more goes
///   there this session, and nothing is shown. <c>400</c>, <c>401</c>, <c>413</c> and <c>429</c> are
///   dropped quietly.</description></item>
///   <item><description>Reporting never throws, and the caller never awaits it on an upload's
///   path.</description></item>
/// </list>
/// </summary>
public sealed class ErrorReports
{
    public const int MaxPerSession = 10;
    public const int MaxMessage = 500;
    public const int MaxStack = 4000;
    public const int MaxErrorCode = 64;

    /// <summary>How long a send may take before it is given up; nothing waits on it either way.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    public static readonly string[] Stages = ["read", "map", "upload", "handoff", "other"];

    private readonly Func<ErrorReport, CancellationToken, Task<int>> _send;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unavailable = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private int _admitted;

    /// <param name="send">
    /// Posts one report to the session's API and returns the HTTP status, or 0 when nothing came back
    /// (no network, timeout). Production passes <see cref="Api.RslCompanionApiClient.SendErrorReportAsync"/>.
    /// </param>
    public ErrorReports(Func<ErrorReport, CancellationToken, Task<int>> send) => _send = send;

    /// <summary>
    /// Whether this error may be reported at all this session: it is new, the session is under its
    /// cap, and <paramref name="server"/> has not answered 404. Spends the error's one chance, so call
    /// it before asking the user, not after.
    /// </summary>
    public bool Admit(ErrorReport report, string server)
    {
        lock (_gate)
        {
            if (_unavailable.Contains(server)) return false;
            if (_admitted >= MaxPerSession) return false;
            if (!_seen.Add(report.Stage + "|" + report.ErrorCode)) return false;
            _admitted++;
            return true;
        }
    }

    /// <summary>Whether <paramref name="server"/> answered 404 earlier this session.</summary>
    public bool IsUnavailable(string server)
    {
        lock (_gate) return _unavailable.Contains(server);
    }

    /// <summary>
    /// Sends a report <see cref="Admit"/> let through. Never throws; every failure is a quiet drop.
    /// </summary>
    public async Task<ErrorReportOutcome> SendAsync(ErrorReport report, string server, CancellationToken ct = default)
    {
        if (IsUnavailable(server)) return ErrorReportOutcome.Unavailable;
        int status;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SendTimeout);
            status = await _send(report, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            return ErrorReportOutcome.Dropped;
        }

        if (status == 404)
        {
            lock (_gate) _unavailable.Add(server);
            return ErrorReportOutcome.Unavailable;
        }
        return status is >= 200 and < 300 ? ErrorReportOutcome.Sent : ErrorReportOutcome.Dropped;
    }

    /// <summary>
    /// Builds a report, scrubbed and capped. <paramref name="sensitive"/> is anything this session knows
    /// that must not leave the PC even by accident: the game account's id and name, the signed-in
    /// email and display name. Each is replaced wherever it appears, on top of the pattern scrubbing.
    /// </summary>
    public static ErrorReport Create(
        string stage, string errorCode, string message, string? stack,
        string uploaderVersion, string? gameVersion, string? gameAssemblyHash,
        IEnumerable<string?> sensitive, DateTimeOffset? occurredAt = null)
    {
        if (Array.IndexOf(Stages, stage) < 0) stage = "other";
        // Under three characters a "secret" would blank ordinary words; the patterns cover those cases.
        var secrets = sensitive.Select(s => s?.Trim()).Where(s => s is { Length: >= 3 }).Select(s => s!).ToArray();
        return new ErrorReport(
            UploaderVersion: Cap(uploaderVersion, 32),
            GameVersion: gameVersion is { Length: > 0 } gv ? Cap(gv, 32) : null,
            GameBuildHash: BuildHash(gameAssemblyHash),
            Stage: stage,
            ErrorCode: Cap(Regex.Replace(errorCode, @"[^A-Za-z0-9._\-]", "-"), MaxErrorCode),
            Message: Cap(Scrub(message, secrets), MaxMessage),
            Stack: stack is { Length: > 0 } st ? Cap(Scrub(st, secrets), MaxStack) : null,
            Os: Cap(OsLabel(), 64),
            OccurredAt: (occurredAt ?? DateTimeOffset.UtcNow).ToUniversalTime());
    }

    /// <summary>
    /// A stable code for an exception, for grouping on the server: the stage, the exception's type and
    /// a short hash of its scrubbed message with every number blanked, so the same failure with a
    /// different address or count groups as one.
    /// </summary>
    public static string CodeFor(string stage, Exception ex) => CodeFor(stage, ex.GetType().Name, ex.Message);

    /// <summary><see cref="CodeFor(string, Exception)"/> for a failure that is only a kind and a message.</summary>
    public static string CodeFor(string stage, string kind, string message)
    {
        var shape = Regex.Replace(Scrub(message, []), @"\d+", "#");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(shape)))[..8];
        return Cap($"{stage}.{kind}.{hash}", MaxErrorCode);
    }

    /// <summary>The first 16 hex characters of the GameAssembly hash, lower case, or null.</summary>
    internal static string? BuildHash(string? hash)
    {
        if (hash is null || hash.Length < 16) return null;
        var head = hash[..16].ToLowerInvariant();
        return head.All(Uri.IsHexDigit) ? head : null;
    }

    /// <summary>"Windows 11 26100": the marketing name Windows itself no longer reports, from the build.</summary>
    internal static string OsLabel()
    {
        var v = Environment.OSVersion.Version;
        return OperatingSystem.IsWindows()
            ? $"Windows {(v.Build >= 22000 ? 11 : 10)} {v.Build}"
            : System.Runtime.InteropServices.RuntimeInformation.OSDescription;
    }

    // C:\Users\<name>, \\?\C:\Users\<name>, C:/Users/<name>: the name is the segment after Users.
    private static readonly Regex UserPath = new(@"(?i)\b[A-Z]:[\\/]+Users[\\/]+[^\\/:*?""<>|\r\n]+", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
    private static readonly Regex Jwt = new(@"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*", RegexOptions.Compiled);
    private static readonly Regex Bearer = new(@"(?i)\bBearer\s+\S+", RegexOptions.Compiled);
    private static readonly Regex QuerySecret = new(@"(?i)\b(code|token|key|rt|idToken|refreshToken)=[^&\s""']+", RegexOptions.Compiled);
    // Memory addresses and offsets, which the rules put out of bounds, and any hex blob.
    private static readonly Regex HexLiteral = new(@"(?i)\b0x[0-9a-f]+\b", RegexOptions.Compiled);
    // Ids and keys: 20+ characters mixing letters and digits (a Firebase uid is 28). Code names in a
    // stack are letters only, or short, so they stay.
    private static readonly Regex LongToken = new(
        @"\b(?=[A-Za-z0-9+/_\-]*\d)(?=[A-Za-z0-9+/_\-]*[A-Za-z])[A-Za-z0-9+/_\-]{20,}={0,2}", RegexOptions.Compiled);
    // In-game account ids are 8–10 digits, and a value read from memory can be any number: six digits
    // or more is never a line number or a status code, so it goes.
    private static readonly Regex LongNumber = new(@"\d{6,}", RegexOptions.Compiled);

    /// <summary>
    /// Strips what the report must never carry. The Windows profile path becomes
    /// <c>%USERPROFILE%</c> wherever it appears (its real location first, then any
    /// <c>X:\Users\&lt;name&gt;</c>), the bare user name becomes <c>%USERNAME%</c>, and emails,
    /// tokens, hex addresses, long numbers and each of <paramref name="secrets"/> are replaced.
    /// </summary>
    public static string Scrub(string text, IReadOnlyCollection<string> secrets)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3)
        {
            text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            text = text.Replace(profile.Replace('\\', '/'), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        text = UserPath.Replace(text, "%USERPROFILE%");

        // Longest first, so a name that contains another is replaced whole.
        foreach (var secret in secrets.OrderByDescending(s => s.Length))
            text = text.Replace(secret, "<redacted>", StringComparison.OrdinalIgnoreCase);

        text = Jwt.Replace(text, "<token>");
        text = Bearer.Replace(text, "Bearer <token>");
        text = QuerySecret.Replace(text, m => m.Groups[1].Value + "=<redacted>");
        text = Email.Replace(text, "<email>");
        text = HexLiteral.Replace(text, "0x?");
        text = LongToken.Replace(text, "<redacted>");
        text = LongNumber.Replace(text, "<number>");

        // Last, as a word: a user name like "Admin" or "user" must not eat "UserContext".
        var user = Environment.UserName;
        if (user.Length >= 3)
            text = Regex.Replace(text, $@"(?i)(?<![A-Za-z0-9]){Regex.Escape(user)}(?![A-Za-z0-9])", "%USERNAME%");

        return text;
    }

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
