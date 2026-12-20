using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RslCompanionUploader.Forms;

/// <summary>
/// The whole application UI, rendered as one full-window WebView2 page so it matches rslcompanion.com
/// rather than looking like native WinForms chrome. The C# side stays the backend: it owns all data
/// and pushes a single view-state into the page, and receives back only the actions the page can
/// trigger — <c>export</c>, <c>signIn</c>, <c>signOut</c>, <c>refresh</c>, <c>openUrl</c>,
/// <c>removeAccount</c> (a tile's Remove link; MainForm confirms before deleting),
/// <c>installUpdate</c> (the update banner, which installs rather than opening a page),
/// <c>logDetail</c> (the activity console's diagnostics toggle — admins only), and the "Send
/// feedback" dialog's <c>copyLog</c> and <c>feedback</c> (its submit), and <c>menu</c> (a Help
/// menu item, by id). The Help menu's rows come from <see cref="MainForm"/>'s hidden native menu
/// items (<see cref="SetHelpMenu"/>), which stay the record of their state. An uncovered game build is covered
/// automatically (server certify, then local calibration) rather than through anything on this page.
///
/// The page is a top bar (brand + connection pill + Help menu + identity, whose account dropdown
/// holds refresh and sign out), an optional update banner, the accounts grid, and a collapsible activity console,
/// with an "Open RSL Companion" bar above it.
///
/// <para><b>Tiles are status, with one exception: the account the running game is on.</b> That tile
/// — and only that one — carries the game-reading action ("Update user data", or "Add this game
/// account" when it isn't imported yet). It reads the live process, so it can never target any other
/// tile; putting it on the tile it acts on is what makes the target obvious. Every other tile stays
/// unselectable status. When no game is reachable no tile carries buttons at all.</para>
///
/// Initialization is async and degrades gracefully: if the WebView2 runtime is missing, a plain label
/// is shown instead of throwing. State and log lines pushed before the view is ready are buffered and
/// flushed once it loads.
/// </summary>
public sealed class AppShell : Panel
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Label _fallback = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Color.Gray,
        Text = "Loading…",
    };

    private bool _ready;

    // The full view-state pushed into the page. Plain fields; PushState serializes a snapshot.
    private bool _signedIn;
    private string? _user;
    private string? _email;
    private object? _status;                 // { kind, text } or null (public builds have no game status)
    private object? _update;                 // { version } or null
    private string? _updateStatus;           // download progress / "restart to install" text, or null
    private bool _updateStatusClickable;     // whether that text is still an offer rather than a status
    private object? _updateLink;             // { url, text } shown beside the status, or null
    private string? _notice;                 // dismissible one-off notice text, or null
    private IReadOnlyList<Tile> _accounts = Array.Empty<Tile>();
    private int? _identified;
    private int? _detectedUserId;
    private string? _detectedName;
    private bool _busy;
    private string? _busyKind;               // "export" | null — drives which button shows progress
    private bool _exportAvailable;
    private string? _frontendUrl;            // target of the "Open RSL Companion" button
    private object? _environment;            // { label, host } when the session is not on prod, else null
    private bool _logDetail;                 // false = plain-language activity only; true = engine diagnostics too
    private bool _isAdmin;                   // RSL Companion admin: the only viewer who gets diagnostics at all
    private IReadOnlyList<MenuEntry> _helpMenu = Array.Empty<MenuEntry>(); // the top bar's Help dropdown

    // Log lines produced before the page is ready, flushed on load. Detail lines are kept even while
    // they are hidden, so switching the toggle on reveals what already happened rather than starting
    // a fresh trace the user would have to reproduce.
    private readonly List<(string Line, bool Detail)> _pendingLog = new();

    /// <summary>Raised (on the UI thread) when the live tile's "Update user data" button is clicked.</summary>
    public event Action? ExportRequested;

    /// <summary>Raised with a URL the page asked to open (the "Open RSL Companion" bar).</summary>
    public event Action<string>? OpenUrlRequested;

    /// <summary>
    /// Raised when the update banner is clicked. The banner downloads and installs the new version
    /// rather than opening the release page — <see cref="MainForm"/> falls back to a browser only when
    /// there is nothing installable (no installer asset, or an MSIX build that the Store owns).
    /// </summary>
    public event Action? InstallUpdateRequested;

    /// <summary>Raised when the user dismisses the one-off notice banner (its "×" button).</summary>
    public event Action? NoticeDismissRequested;

    /// <summary>Raised when the top-bar (or signed-out CTA) "Sign In" button is clicked.</summary>
    public event Action? SignInRequested;

    /// <summary>Raised when "Sign out" is chosen from the top-bar account menu.</summary>
    public event Action? SignOutRequested;

    /// <summary>Raised by the accounts header's Refresh button or "Refresh accounts" in the top-bar account menu.</summary>
    public event Action? RefreshRequested;

    /// <summary>
    /// A tile's "Remove" link, carrying that tile's in-game id. Only a request: MainForm confirms it
    /// natively and checks the id is one of the loaded accounts before anything is deleted.
    /// </summary>
    public event Action<int>? RemoveAccountRequested;

    /// <summary>
    /// Raised when the Edit alias dialog saves a custom privacy name for an owned account tile.
    /// Answer with <see cref="SetAliasResult"/> — the dialog stays open until it hears back.
    /// </summary>
    public event Action<int, string>? AliasSaveRequested;

    /// <summary>
    /// Raised when the Edit alias dialog turns off the privacy alias for an owned account tile.
    /// Answer with <see cref="SetAliasResult"/> — the dialog stays open until it hears back.
    /// </summary>
    public event Action<int>? AliasClearRequested;

    /// <summary>Raised with the new value when the activity console's "Details" toggle is clicked.</summary>
    public event Action<bool>? LogDetailChanged;

    /// <summary>
    /// Raised when the feedback dialog's "Copy log" button is clicked. It lives there rather than on
    /// the console because the only reason to copy the log is to hand it to someone about a problem.
    /// </summary>
    public event Action? CopyLogRequested;

    /// <summary>
    /// Raised when the feedback dialog is submitted, with its category (<c>bug</c> / <c>feature</c> /
    /// <c>general</c>), the text, and whether the user chose to attach the last run's log. Answer
    /// with <see cref="SetFeedbackResult"/> — the dialog stays open, busy, until it hears back.
    /// </summary>
    public event Action<string, string, bool>? FeedbackSubmitted;

    /// <summary>Raised with the <see cref="MenuEntry.Id"/> of a Help menu item the user picked.</summary>
    public event Action<string>? MenuItemInvoked;

    /// <summary>
    /// Raised once if the WebView2 runtime could not be started. The page and its Help menu are then
    /// missing, so the form brings its native menu back as the way to reach Check for updates and About.
    /// </summary>
    public event Action? WebViewUnavailable;

    /// <summary>The page's own window buttons: <c>min</c>, <c>max</c> (toggles restore) or <c>close</c>.</summary>
    public event Action<string>? WindowCommand;

    /// <summary>
    /// The top bar's background colour, sent whenever the theme applies (including Windows switching
    /// light/dark under System), so the form's thin top resize strip matches the bar it sits on.
    /// </summary>
    public event Action<Color>? ChromeColorChanged;

    private bool _maximized;

    /// <summary>Tells the page whether the window is maximized, so its middle button reads Restore.</summary>
    public void SetMaximized(bool maximized) { if (_maximized == maximized) return; _maximized = maximized; PushState(); }

    /// <summary>
    /// One row of the top bar's Help menu: an action, or a separator (<see cref="Separator"/>).
    /// <see cref="Checked"/> is null for a plain action and true/false for a toggle.
    /// </summary>
    /// <summary>
    /// One row of the Actions menu. Consecutive entries sharing a <paramref name="Group"/> are drawn as
    /// one row of choices labelled with the group (the Theme picker), the checked one highlighted.
    /// </summary>
    public sealed record MenuEntry(string Id, string Label, bool Enabled = true, bool? Checked = null, bool Separator = false, string? Group = null);

    /// <summary>Replaces the Help menu's rows. <see cref="MainForm"/> builds them from its menu items' live state.</summary>
    public void SetHelpMenu(IReadOnlyList<MenuEntry> entries) { _helpMenu = entries; PushState(); }

    private string _theme = "system";

    /// <summary>The page's colour theme: <c>system</c>, <c>light</c>, <c>black</c> or <c>blue</c>.</summary>
    public void SetTheme(string theme) { _theme = theme; PushState(); }

    public AppShell()
    {
        Controls.Add(_fallback);
        Controls.Add(_web);
    }


    /// <summary>Async-initializes the WebView2 and loads the page. Call once, from the UI thread.</summary>
    public async void Start()
    {
        try
        {
            await _web.EnsureCoreWebView2Async(await WebViewEnvironment.GetAsync());

            _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            // The window has no native title bar: the top bar is the caption, through `app-region: drag`.
            // WebView2 then moves the window on a drag, maximizes on a double-click and opens the system
            // menu on a right-click, exactly as a real caption would. Runtimes before 1.0.2420 lack it,
            // and on one of those the window can still be moved with Win+arrows.
            try { _web.CoreWebView2.Settings.IsNonClientRegionSupportEnabled = true; } catch { }
            _web.CoreWebView2.WebMessageReceived += OnWebMessage;
            _web.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) return;
                _ready = true;
                foreach (var (line, detail) in _pendingLog) Post(new { type = "log", line, detail });
                _pendingLog.Clear();
                PushState();
            };

            // The saved theme goes into the markup itself, so the first paint is already in it rather
            // than flashing the system colours until the first state push lands.
            _web.CoreWebView2.NavigateToString(_theme == "system" ? Html : Html.Replace("<html>", $"<html data-theme='{_theme}'>"));
            _fallback.Visible = false;
            _web.Visible = true;
        }
        catch (Exception ex)
        {
            _fallback.Visible = true;
            _fallback.Text = "This app needs the Microsoft Edge WebView2 Runtime, which appears to be missing.\n\n"
                           + "Reinstall the app to add it, or get it from https://go.microsoft.com/fwlink/p/?LinkId=2124703\n\n"
                           + ex.Message;
            WebViewUnavailable?.Invoke();
        }
    }

    /// <summary>Marks the UI signed in and sets the identity shown in the top-bar account menu.</summary>
    public void SetUser(string? name, string? email, ApiTarget target)
    {
        _signedIn = true;
        _user = name;
        _email = email;
        // A dev session is badged in the top bar for as long as it lasts, so an upload to dev is never
        // mistaken for a prod sync. Prod shows nothing: it is what every user is on.
        _environment = target.IsProduction ? null : new { label = target.Name.ToUpperInvariant(), host = target.ApiHost };
        PushState();
    }

    /// <summary>
    /// Resets the UI to the signed-out state: the top bar shows a "Sign In" button, the body shows a
    /// sign-in prompt, and any account/detection state from the previous session is cleared.
    /// </summary>
    public void SetSignedOut()
    {
        _signedIn = false;
        _user = null;
        _email = null;
        _environment = null;
        _accounts = Array.Empty<Tile>();
        _identified = null;
        _detectedUserId = null;
        _detectedName = null;
        PushState();
    }

    /// <summary>Sets the connection pill. Pass null (public builds) to hide it and treat the game as unknown.</summary>
    public void SetStatus(string? kind, string? text)
    {
        _status = kind is null ? null : new { kind, text };
        PushState();
    }

    /// <summary>Shows (or clears, with null) the "update available" banner.</summary>
    public void SetUpdate(string? version)
    {
        _update = version is null ? null : new { version };
        if (version is null) { _updateStatus = null; _updateLink = null; }
        PushState();
    }

    /// <summary>
    /// Replaces the banner's text while an update is downloading, or once one is staged and waiting
    /// for a restart. Null restores the plain "click to update" wording, which is what a failed
    /// attempt wants — the banner is the retry.
    ///
    /// <para><paramref name="clickable"/> separates the two: a download in progress is a status line
    /// and must not accept a second click, while "downloaded — restart to install" is an offer and
    /// has to stay pressable.</para>
    ///
    /// <para><paramref name="linkUrl"/> adds a secondary way out beside the text — the manual download
    /// page when the automatic route failed. It is a link the user may take, <b>not</b> a browser the
    /// app opens on them: a failed update belongs in the banner that promised it, where the retry also
    /// lives, rather than in a tab that appears while they are looking somewhere else.</para>
    /// </summary>
    public void SetUpdateStatus(string? status, bool clickable = false, string? linkUrl = null, string? linkText = null)
    {
        _updateStatus = status;
        _updateStatusClickable = clickable;
        _updateLink = linkUrl is null ? null : new { url = linkUrl, text = linkText ?? linkUrl };
        PushState();
    }

    /// <summary>
    /// Shows a one-off notice the user must actively dismiss (its own "×", not a click-to-act
    /// banner). Used for things worth surfacing once — e.g. "recalibrated for a new game version" —
    /// that would otherwise be missed inside the collapsed activity console.
    /// </summary>
    public void SetNotice(string? text) { _notice = text; PushState(); }

    /// <summary>The notice currently shown, or null.</summary>
    public string? Notice => _notice;

    /// <summary>Replaces the tile list. Drops the in-game highlight if its account is no longer present.</summary>
    public void SetAccounts(IReadOnlyList<Tile> accounts)
    {
        _accounts = accounts;
        if (_identified is int id && accounts.All(a => a.UserId != id)) _identified = null;
        PushState();
    }

    /// <summary>Marks the tile that matches the currently identified running game account.</summary>
    public void SetIdentified(int? userId) { _identified = userId; PushState(); }

    /// <summary>Shows (or clears, with null userId) a tile for a running game account not imported yet.</summary>
    public void SetDetectedAccount(int? userId, string? name)
    {
        _detectedUserId = userId;
        _detectedName = name;
        PushState();
    }

    /// <summary>
    /// Reflects an in-flight operation: every action button is disabled, and the one named by
    /// <paramref name="kind"/> ("export") shows progress in place, rather than the page only greying
    /// everything out.
    /// </summary>
    public void SetBusy(bool busy, string? kind = null)
    {
        _busy = busy;
        _busyKind = busy ? kind : null;
        PushState();
    }

    /// <summary>Whether the export actions exist at all (false in public builds without the engine).</summary>
    public void SetExportAvailable(bool available) { _exportAvailable = available; PushState(); }

    /// <summary>Target of the "Open RSL Companion" button (<c>AppConfig.FrontendUrl</c>).</summary>
    public void SetFrontendUrl(string? url) { _frontendUrl = url; PushState(); }

    /// <summary>
    /// Appends a timestamped line to the activity console. <paramref name="detail"/> marks a line as
    /// diagnostic — engine internals, addresses, timings — which the page holds but only shows while
    /// the console's "Details" toggle is on. Default false: a line with no level stated is one a
    /// player is meant to read.
    /// </summary>
    public void Log(string message, bool detail = false, DateTime? at = null)
    {
        var line = $"[{at ?? DateTime.Now:HH:mm:ss}] {message}";
        if (!_ready || _web.CoreWebView2 is null) { _pendingLog.Add((line, detail)); return; }
        Post(new { type = "log", line, detail });
    }

    /// <summary>Sets whether diagnostic lines are shown, without discarding the ones already logged.</summary>
    public void SetLogDetail(bool detail) { _logDetail = detail; PushState(); }

    /// <summary>
    /// Whether the viewer is an RSL Companion admin. Only an admin gets the "Details" toggle; for
    /// anyone else the page shows plain lines only, whatever <see cref="SetLogDetail"/> last said.
    /// </summary>
    public void SetAdmin(bool isAdmin) { _isAdmin = isAdmin; PushState(); }

    /// <summary>
    /// Drops every diagnostic line the page (or the pre-load buffer) holds. Called when the viewer
    /// stops being an admin — a sign-out — so the next person at this window cannot read the trace.
    /// </summary>
    public void PurgeDetailLog()
    {
        _pendingLog.RemoveAll(l => l.Detail);
        if (_ready && _web.CoreWebView2 is not null) Post(new { type = "purgeDetail" });
    }

    /// <summary>Confirms a "Copy log" click on its button ("Copied" / "Nothing to copy yet").</summary>
    public void SetCopyResult(string text)
    {
        if (_ready && _web.CoreWebView2 is not null) Post(new { type = "copyResult", text });
    }

    /// <summary>
    /// Answers a <see cref="FeedbackSubmitted"/>: on success the dialog closes; on failure it stays
    /// open with the user's text intact and shows <paramref name="message"/>.
    /// </summary>
    public void SetFeedbackResult(bool ok, string message)
    {
        if (_ready && _web.CoreWebView2 is not null) Post(new { type = "feedbackResult", ok, message });
    }

    /// <summary>
    /// Answers an <see cref="AliasSaveRequested"/> or <see cref="AliasClearRequested"/>: on success
    /// the dialog closes; on failure it stays open and shows <paramref name="message"/>.
    /// </summary>
    public void SetAliasResult(bool ok, string message)
    {
        if (_ready && _web.CoreWebView2 is not null) Post(new { type = "aliasResult", ok, message });
    }

    private void PushState()
    {
        if (!_ready || _web.CoreWebView2 is null) return;
        Post(new
        {
            type = "state",
            signedIn = _signedIn,
            user = _user,
            userEmail = _email,
            status = _status,
            update = _update,
            updateStatus = _updateStatus,
            updateClickable = _updateStatusClickable,
            updateLink = _updateLink,
            notice = _notice,
            accounts = _accounts,
            identifiedUserId = _identified,
            detected = _detectedUserId is int id ? new { userId = id, name = _detectedName ?? $"Account {id}" } : null,
            busy = _busy,
            busyKind = _busyKind,
            exportAvailable = _exportAvailable,
            frontendUrl = _frontendUrl,
            environment = _environment,
            logDetail = _isAdmin && _logDetail,
            isAdmin = _isAdmin,
            helpMenu = _helpMenu.Select(m => new { id = m.Id, label = m.Label, enabled = m.Enabled, @checked = m.Checked, sep = m.Separator, group = m.Group }),
            theme = _theme,
            maximized = _maximized,
            version = AboutForm.DisplayVersion,
        });
    }

    private void Post(object payload) => _web.CoreWebView2!.PostWebMessageAsJson(JsonSerializer.Serialize(payload));

    // WebView2 raises this on the UI thread, so it is safe to raise events straight through.
    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var t)) return;
            switch (t.GetString())
            {
                case "export": ExportRequested?.Invoke(); break;
                case "signIn": SignInRequested?.Invoke(); break;
                case "signOut": SignOutRequested?.Invoke(); break;
                case "refresh": RefreshRequested?.Invoke(); break;
                case "dismissNotice": NoticeDismissRequested?.Invoke(); break;
                case "installUpdate": InstallUpdateRequested?.Invoke(); break;
                case "logDetail" when root.TryGetProperty("detail", out var d):
                    LogDetailChanged?.Invoke(d.ValueKind == JsonValueKind.True);
                    break;
                case "copyLog": CopyLogRequested?.Invoke(); break;
                case "feedback" when root.TryGetProperty("message", out var fm) && fm.GetString() is string text:
                    FeedbackSubmitted?.Invoke(
                        root.TryGetProperty("category", out var fc) ? fc.GetString() ?? "general" : "general",
                        text,
                        root.TryGetProperty("includeLog", out var fl) && fl.ValueKind == JsonValueKind.True);
                    break;
                case "menu" when root.TryGetProperty("id", out var mi) && mi.GetString() is string menuId:
                    MenuItemInvoked?.Invoke(menuId);
                    break;
                case "openUrl" when root.TryGetProperty("url", out var u) && u.GetString() is string url:
                    OpenUrlRequested?.Invoke(url);
                    break;
                case "window" when root.TryGetProperty("op", out var op) && op.GetString() is string wop:
                    WindowCommand?.Invoke(wop);
                    break;
                case "chrome" when root.TryGetProperty("bg", out var bg) && bg.GetString() is string bgs:
                    if (ParseCssColor(bgs) is Color c) ChromeColorChanged?.Invoke(c);
                    break;
                case "removeAccount" when root.TryGetProperty("userId", out var ru) && ru.TryGetInt32(out var removeId):
                    RemoveAccountRequested?.Invoke(removeId);
                    break;
                case "saveAlias" when root.TryGetProperty("userId", out var su) && su.TryGetInt32(out var saveId)
                                      && root.TryGetProperty("alias", out var sa) && sa.GetString() is string aliasText:
                    AliasSaveRequested?.Invoke(saveId, aliasText);
                    break;
                case "clearAlias" when root.TryGetProperty("userId", out var cu) && cu.TryGetInt32(out var clearId):
                    AliasClearRequested?.Invoke(clearId);
                    break;
            }
        }
        catch
        {
            // Malformed message — ignore.
        }
    }

    /// <summary>
    /// Compact per-account payload sent to the page.
    ///
    /// <para><paramref name="LastSyncIso"/> is the raw instant (ISO-8601), never a formatted label.
    /// "14 min ago" is only true for the instant it is written: formatting it here froze the age at
    /// render time, so a window left open showed the gap between the last sync and the last time the
    /// tiles happened to be rebuilt — reading as far more recent than the truth. The page renders the
    /// relative text and re-renders it on a ticker.</para>
    /// </summary>
    public sealed record Tile(
        [property: JsonPropertyName("userId")] int UserId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("clanName")] string? ClanName,
        [property: JsonPropertyName("heroCount")] int HeroCount,
        [property: JsonPropertyName("artifactCount")] int ArtifactCount,
        [property: JsonPropertyName("lastSync")] string? LastSyncIso = null,
        [property: JsonPropertyName("accessoryCount")] int? AccessoryCount = null,
        [property: JsonPropertyName("sharing")] Sharing? Sharing = null,
        [property: JsonPropertyName("sharedWithMe")] bool SharedWithMe = false,
        [property: JsonPropertyName("isAliased")] bool IsAliased = false);

    /// <summary>
    /// The account's sharing state, drawn as a Shared / Not shared switch that opens the site's
    /// sharing settings (<paramref name="Url"/>). Null on the tile only when the server couldn't say,
    /// and then the tile shows nothing about sharing.
    /// </summary>
    public sealed record Sharing(
        [property: JsonPropertyName("shared")] bool Shared,
        [property: JsonPropertyName("public")] bool Public,
        [property: JsonPropertyName("clan")] string? Clan,
        [property: JsonPropertyName("link")] bool Link,
        [property: JsonPropertyName("editing")] bool Editing,
        [property: JsonPropertyName("viewers")] int Viewers,
        [property: JsonPropertyName("url")] string Url);

    /// <summary>Reads the <c>rgb(r, g, b)</c> form getComputedStyle reports. Null for anything else.</summary>
    private static Color? ParseCssColor(string css)
    {
        var m = System.Text.RegularExpressions.Regex.Match(css, @"^rgba?\((\d+),\s*(\d+),\s*(\d+)");
        return m.Success
            ? Color.FromArgb(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))
            : null;
    }

    private static readonly string Html = HtmlTemplate.Replace("__LOGO_SRC__", BuildLogoDataUri());

    /// <summary>
    /// Renders the exe's own icon into the page's brand mark instead of an "RC" text placeholder, so
    /// the in-page logo actually matches the taskbar/title-bar icon the user already recognises.
    /// </summary>
    private static string BuildLogoDataUri()
    {
        try
        {
            // Do NOT dispose this: AppIcon.Value (and SystemIcons.Application) are shared, long-lived
            // icons reused by every window's title bar. Disposing here left later windows (the sign-in
            // splash) setting Form.Icon to a dead handle → ObjectDisposedException on show.
            var icon = AppIcon.Value ?? SystemIcons.Application;
            using var bitmap = icon.ToBitmap();
            using var ms = new MemoryStream();
            bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch
        {
            return "";
        }
    }

    private const string HtmlTemplate = @"<!doctype html>
<html><head><meta charset='utf-8'><meta name='viewport' content='width=device-width, initial-scale=1'>
<style>
  :root { color-scheme: light dark;
          --bg:#fafafa; --fg:#1e1e1e; --sub:#6b6b6b; --mut:#8a8a8a; --card:#fff; --panel:#f2f2f2; --line:#000;
          --accent:#2563eb; --accentbg:rgba(37,99,235,.10);
          --ok:#16a34a; --okbg:rgba(22,163,74,.10);
          --warn:#d97706; --warnbg:rgba(217,119,6,.12);
          --bad:#dc2626; --badbg:rgba(220,38,38,.08); }
  /* Themes (Actions ▸ Theme). No data-theme attribute means System: light, or the dark set below
     when Windows is in dark mode. The named ones ignore Windows. Every colour on the page reads
     these tokens, so a theme is only this block. */
  :root[data-theme='light'] { color-scheme: light; }
  :root[data-theme='black'] { color-scheme: dark;
          --bg:#000; --fg:#ececec; --sub:#a3a3a3; --mut:#7a7a7a; --card:#0d0d0d; --panel:#171717; --line:#2a2a2a;
          --accent:#60a5fa; --accentbg:rgba(96,165,250,.14);
          --ok:#4ade80; --okbg:rgba(74,222,128,.10);
          --warn:#fbbf24; --warnbg:rgba(251,191,36,.12);
          --bad:#f87171; --badbg:rgba(248,113,113,.12); }
  :root[data-theme='blue'] { color-scheme: dark;
          --bg:#0b1426; --fg:#e6edf7; --sub:#9fb0cc; --mut:#7487a8; --card:#111d35; --panel:#16243f; --line:#24365a;
          --accent:#60a5fa; --accentbg:rgba(96,165,250,.16);
          --ok:#4ade80; --okbg:rgba(74,222,128,.12);
          --warn:#fbbf24; --warnbg:rgba(251,191,36,.14);
          --bad:#f87171; --badbg:rgba(248,113,113,.14); }
  @media (prefers-color-scheme: dark) {
    :root:not([data-theme]) { --bg:#1b1b1b; --fg:#e8e8e8; --sub:#a0a0a0; --mut:#808080; --card:#262626; --panel:#202020; --line:#0a0a0a;
            --accent:#60a5fa; --accentbg:rgba(96,165,250,.14);
            --ok:#4ade80; --okbg:rgba(74,222,128,.12);
            --warn:#fbbf24; --warnbg:rgba(251,191,36,.14);
            --bad:#f87171; --badbg:rgba(248,113,113,.12); } }
  * { box-sizing:border-box; }
  /* The shell is a fixed frame: only #scroll scrolls. Locking the outer page prevents a spurious
     vertical scrollbar from fractional-pixel rounding under Windows display scaling (125/150%). */
  html, body { height:100%; overflow:hidden; }
  body { margin:0; font-family:'Segoe UI', system-ui, sans-serif; background:var(--bg); color:var(--fg);
         display:flex; flex-direction:column; font-size:13px; }

  #topbar { position:relative; flex:none; display:flex; align-items:center; gap:12px; padding:10px 16px;
            border-bottom:1px solid var(--line); background:var(--card); }
  /* The top bar is the window's caption (the native title bar is gone): dragging it moves the window.
     Everything clickable opts back out, and so do the menus that hang below it. */
  #topbar { app-region:drag; -webkit-app-region:drag; }
  #topbar button, #helpMenu, #accountMenu { app-region:no-drag; -webkit-app-region:no-drag; }
  #ver { font-size:11px; font-weight:500; color:var(--mut); }
  /* Minimize / maximize / close, flush with the window's top-right corner like the native ones. */
  #winctl { flex:none; display:flex; align-self:stretch; margin:-10px -16px -10px 4px; }
  #winctl button { width:46px; border:none; background:none; color:var(--fg); padding:0; cursor:default;
                   display:flex; align-items:center; justify-content:center; }
  #winctl button:hover { background:var(--panel); }
  #winctl #wclose:hover { background:#c42b1c; color:#fff; }
  #winctl svg { width:10px; height:10px; }
  #brand { flex:none; display:flex; align-items:center; gap:8px; font-weight:600; font-size:14px; }
  #logo { width:24px; height:24px; border-radius:6px; object-fit:contain; flex:none; }
  /* Shrinkable so the Sign In button always stays on the top row: when width is tight the status
     pill yields space and ellipsises rather than pushing the button off the row. */
  #pill { display:none; align-items:center; gap:6px; padding:4px 11px; border-radius:999px;
          font-size:12px; font-weight:600; flex:0 1 auto; min-width:0; }
  #pill .txt { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
  #pill .dot { width:8px; height:8px; border-radius:50%; background:currentColor; flex:none; }
  #pill.connected { color:var(--ok); background:var(--okbg); }
  /* Non-prod session. Solid and loud on purpose: its one job is to stop a dev upload passing for a
     prod sync, and a badge that blends in fails at exactly that. */
  #env { display:none; flex:none; align-items:center; gap:6px; padding:3px 9px; border-radius:6px;
         font-size:11px; font-weight:700; letter-spacing:.04em; color:#fff; background:#c2410c; }
  #env .host { font-weight:500; letter-spacing:0; opacity:.9; }
  #pill.loading, #pill.needsCalibration, #pill.signedOut { color:var(--warn); background:var(--warnbg); }
  #pill.calibrating { color:var(--accent); background:var(--accentbg); }
  #pill.notRunning { color:var(--mut); background:var(--panel); }
  #signin { display:none; flex:none; margin-left:auto; padding:6px 18px; border:none; border-radius:8px;
            background:var(--fg); color:var(--bg); font-family:inherit; font-size:13px; font-weight:600;
            cursor:pointer; transition:opacity .12s; }
  #signin:hover { opacity:.85; }

  /* Account avatar button (shown when signed in) + its dropdown menu. */
  #account { display:none; flex:none; margin-left:auto; width:32px; height:32px; border-radius:50%;
             border:none; background:var(--fg); color:var(--bg); font-family:inherit; font-size:12px;
             font-weight:700; cursor:pointer; align-items:center; justify-content:center; padding:0;
             transition:opacity .12s, box-shadow .12s; }
  #account:hover { opacity:.9; }
  #account.open { box-shadow:0 0 0 3px var(--accentbg); }

  #accountMenu { display:none; position:absolute; top:calc(100% + 6px); right:12px; z-index:30; width:264px;
                 background:var(--card); border:1px solid var(--line); border-radius:12px;
                 box-shadow:0 10px 30px rgba(0,0,0,.22); overflow:hidden; }
  #accountMenu.open { display:block; }
  #accountMenu .am-head { display:flex; align-items:center; gap:12px; padding:14px 16px; }
  #accountMenu .am-avatar { width:40px; height:40px; border-radius:50%; background:var(--fg); color:var(--bg);
                            display:flex; align-items:center; justify-content:center; font-weight:700;
                            font-size:15px; flex:none; }
  #accountMenu .am-name { font-size:14px; font-weight:600; color:var(--fg); word-break:break-word; }
  #accountMenu .am-email { font-size:12px; color:var(--sub); word-break:break-word; margin-top:1px; }
  #accountMenu .am-sep { height:1px; background:var(--line); }
  #accountMenu .am-item { display:flex; align-items:center; gap:8px; width:100%; text-align:left;
                          padding:11px 16px; border:none; background:none; font-family:inherit; font-size:13px;
                          color:var(--fg); cursor:pointer; }
  #accountMenu .am-item:hover { background:var(--panel); }

  /* Actions dropdown: the app menu that used to be a native MenuStrip above the page. Drawn as a
     dropdown trigger (label + chevron), not a plain button, so it reads as 'more in here'. It takes
     the top bar's free space (margin-left:auto) so Sign In / the avatar sit beside it at the right. */
  #help { flex:none; margin-left:auto; height:32px; display:none; align-items:center; gap:8px;
          padding:0 10px 0 12px; border-radius:8px; border:1px solid var(--line); background:var(--panel);
          color:var(--fg); font-family:inherit; font-size:13px; font-weight:600; cursor:pointer; }
  #help:hover { border-color:var(--sub); }
  #help.open { border-color:var(--accent); box-shadow:0 0 0 3px var(--accentbg); }
  #help .chev { width:10px; height:10px; flex:none; color:var(--sub); transition:transform .15s ease; }
  #help.open .chev { transform:rotate(180deg); color:var(--accent); }
  #help ~ #signin, #help ~ #account { margin-left:0; }
  #helpMenu { display:none; position:absolute; top:calc(100% + 6px); right:12px; z-index:30; min-width:240px;
              background:var(--card); border:1px solid var(--line); border-radius:12px;
              box-shadow:0 10px 30px rgba(0,0,0,.22); overflow:hidden; padding:4px 0; }
  #helpMenu.open { display:block; }
  #helpMenu .hm-item { display:flex; align-items:center; gap:8px; width:100%; text-align:left;
                       padding:9px 16px; border:none; background:none; font-family:inherit; font-size:13px;
                       color:var(--fg); cursor:pointer; }
  #helpMenu .hm-item:hover:not(:disabled) { background:var(--panel); }
  #helpMenu .hm-item:disabled { color:var(--mut); cursor:default; }
  #helpMenu .hm-check { width:14px; flex:none; text-align:center; color:var(--accent); font-weight:700; }
  #helpMenu .hm-sep { height:1px; background:var(--line); margin:4px 0; }
  /* A group of choices (Theme) drawn as one row of chips; the checked one is filled. */
  #helpMenu .hm-group { display:flex; align-items:center; gap:8px; padding:7px 16px 9px; }
  #helpMenu .hm-glabel { flex:none; font-size:13px; color:var(--fg); margin-right:auto; }
  #helpMenu .hm-chips { display:flex; gap:4px; }
  #helpMenu .hm-chip { padding:3px 9px; border:1px solid var(--line); border-radius:999px; background:none;
                       color:var(--sub); font-family:inherit; font-size:12px; font-weight:600; cursor:pointer; }
  #helpMenu .hm-chip:hover:not(.on) { color:var(--fg); border-color:var(--sub); }
  #helpMenu .hm-chip.on { background:var(--accent); border-color:var(--accent); color:#fff; cursor:default; }
  #helpMenu .hm-head { padding:8px 16px 4px; font-size:11px; font-weight:700; letter-spacing:.06em;
                       text-transform:uppercase; color:var(--mut); }

  .banner { flex:none; display:none; padding:9px 16px; font-size:12px; font-weight:600; cursor:pointer;
            border-bottom:1px solid var(--line); }
  #updateBanner { color:var(--accent); background:var(--accentbg); }
  .banner:hover .txt { text-decoration:underline; }
  /* While the update is downloading/installing the banner is a status line, not a target. */
  .banner.working { cursor:default; }
  .banner.working:hover .txt { text-decoration:none; }
  /* The manual-download way out, shown when the automatic one failed. Its own target, so a click on
     it opens the page rather than starting the retry the rest of the banner offers. */
  .banner .alt { color:inherit; text-decoration:underline; cursor:pointer; opacity:.85; margin-left:6px; }
  .banner .alt:hover { opacity:1; }

  .notice-banner { flex:none; display:none; align-items:center; justify-content:space-between; gap:12px;
                    padding:9px 16px; font-size:12px; font-weight:600; border-bottom:1px solid var(--line);
                    color:var(--ok); background:var(--okbg); }
  .notice-banner .txt { flex:1 1 auto; }
  .notice-banner .close { flex:none; border:none; background:none; color:inherit; font-family:inherit;
                           font-size:16px; line-height:1; padding:0 2px; cursor:pointer; opacity:.75; }
  .notice-banner .close:hover { opacity:1; }

  #scroll { flex:1 1 auto; min-height:0; overflow:auto; padding:16px; display:flex; flex-direction:column; }
  #secHdr { display:none; align-items:baseline; justify-content:space-between; margin-bottom:12px; }
  #secHdr .lbl { font-size:12px; font-weight:600; color:var(--sub); text-transform:uppercase; letter-spacing:.04em; }
  #secHdr .cnt { font-size:12px; color:var(--mut); }
  #secHdr .right { display:flex; align-items:baseline; gap:12px; }
  /* Re-reads the accounts from RSL Companion: counts, clan, last sync and sharing all change on the
     site without this app doing anything, and the 5-minute background reload is too slow to wait on. */
  #refreshBtn { padding:4px 12px; border:1px solid var(--line); border-radius:8px; background:var(--card);
                color:var(--fg); font-family:inherit; font-size:12px; font-weight:600; cursor:pointer; }
  #refreshBtn:hover:not(:disabled) { background:var(--panel); }
  #refreshBtn:disabled { opacity:.55; cursor:default; }
  /* auto-fill packs as many columns as fit, so a maximised window makes columns *narrower* (down to
     the minimum), not wider — the min has to hold a tile's widest row on its own. */
  #grid { display:grid; grid-template-columns:repeat(auto-fill, minmax(250px, 1fr)); gap:12px; }

  /* Tiles are status and cannot be selected — with one exception: the tile for the account the
     running game is on carries the game-reading action (see .tile .actions below). It reads the
     live process, so no other tile could ever be its target. */
  .tile { position:relative; border:1px solid var(--line); border-radius:12px; background:var(--card);
          padding:14px; transition:border-color .12s, background .12s, box-shadow .12s; }
  .tile.identified { border-color:var(--ok); border-width:2px; background:var(--okbg); }
  .tile.selected:not(.identified) { border-color:var(--accent); box-shadow:0 0 0 2px var(--accent) inset; }
  .tile .head { display:flex; align-items:center; gap:10px; }
  .tile .avatar { width:34px; height:34px; border-radius:9px; background:var(--panel); color:var(--fg);
                  display:flex; align-items:center; justify-content:center; font-weight:600; font-size:13px; flex:none; }
  .tile.identified .avatar { background:var(--card); color:var(--ok); }
  /* min-width:0 lets a long name wrap inside the tile instead of widening it. */
  .tile .who { min-width:0; }
  .tile .name-row { display:flex; align-items:center; flex-wrap:wrap; gap:4px 6px; }
  .tile .name { font-size:15px; font-weight:600; word-break:break-word; }
  .tile.identified .name { color:var(--ok); }
  .tile .clan { font-size:12px; color:var(--sub); word-break:break-word; margin-top:2px; }
  /* Wrap whole stats, never mid-stat: at the narrow end a column is one tile wide, not two. */
  .tile .meta { font-size:12px; color:var(--sub); margin-top:10px; display:flex; flex-wrap:wrap; gap:4px 16px; }
  .tile .meta span { white-space:nowrap; }
  /* A sentence, not a count: it may wrap rather than run out of a narrow tile. */
  .tile .meta span.wrap { white-space:normal; min-width:0; }
  .tile.identified .meta { color:var(--ok); }
  .tile .synced { font-size:11px; color:var(--mut); }
  .tile.identified .synced { color:var(--ok); }
  /* Last-synced on the left, the Remove link on the right. Remove is deliberately quiet: it deletes
     data from the site, so it is a small link that asks first, never a button beside Update. */
  .tile .foot { display:flex; align-items:baseline; justify-content:space-between; gap:8px; margin-top:8px; }
  .tile .alias-btn { display:inline-flex; align-items:center; gap:4px; padding:1px 7px; border-radius:999px;
                     border:1px solid var(--line); background:var(--panel); color:var(--sub);
                     font-family:inherit; font-size:10.5px; font-weight:600; line-height:1.4;
                     cursor:pointer; white-space:nowrap; transition:border-color .12s, color .12s, background .12s; }
  .tile .alias-btn svg { width:10px; height:10px; flex:none; }
  .tile .alias-btn:hover:not(:disabled) { border-color:var(--accent); color:var(--accent); background:var(--accentbg); }
  .tile .alias-btn.on { border-color:transparent; background:var(--accentbg); color:var(--accent); }
  .tile .alias-btn.on:hover:not(:disabled) { border-color:var(--accent); filter:brightness(1.06); }
  .tile .alias-btn:disabled { opacity:.55; cursor:default; }
  .tile .alias-badge { display:inline-block; padding:1px 6px; border-radius:999px;
                       background:var(--accentbg); color:var(--accent); font-size:10px; font-weight:700;
                       letter-spacing:.02em; }
  .tile .remove { margin-left:auto; padding:0; border:none; background:none; color:var(--mut); font-family:inherit;
                  font-size:11px; font-weight:600; cursor:pointer; white-space:nowrap; }
  .tile .remove:hover:not(:disabled) { color:var(--bad); text-decoration:underline; }
  .tile .remove:disabled { opacity:.55; cursor:default; }

  /* Sharing: a small Shared / Not shared switch. It shows the state and is not a toggle — clicking
     it in either state opens the account's sharing settings on the site, where the change is made.
     It sits under the name and clan, not in the head row: beside the old 'In game' badge it left the
     name a column a few letters wide. */
  .tile .shared { display:inline-flex; align-items:center; margin-top:6px;
                  gap:6px; padding:0; border:none; background:none; color:var(--mut); font-family:inherit;
                  font-size:11px; font-weight:600; white-space:nowrap; cursor:pointer; }
  .tile .shared .track { position:relative; width:26px; height:14px; border-radius:999px; background:var(--mut);
                         opacity:.5; flex:none; transition:background .12s, opacity .12s; }
  .tile .shared .track::after { content:''; position:absolute; top:2px; left:2px; width:10px; height:10px;
                                border-radius:50%; background:#fff; transition:left .12s; }
  .tile .shared.on { color:var(--accent); }
  .tile .shared.on .track { background:var(--accent); opacity:1; }
  .tile .shared.on .track::after { left:14px; }
  .tile .shared:hover .txt { text-decoration:underline; }

  /* Action row on the live tile only. */
  .tile .actions { display:flex; flex-wrap:wrap; gap:8px; margin-top:12px; }
  .tile .actions .btn { flex:1 1 120px; padding:9px 10px; border-radius:8px; border:1px solid transparent;
                        font-family:inherit; font-size:12px; font-weight:600; cursor:pointer;
                        transition:filter .12s, background .12s; }
  .tile .actions .btn.add { background:var(--accent); color:#fff; }
  .tile .actions .btn.update { background:var(--ok); color:#fff; }
  .tile .actions .btn:hover:not(:disabled) { filter:brightness(1.07); }
  .tile .actions .btn:disabled { opacity:.55; cursor:default; filter:none; }

  .tile.detected { border:1px dashed var(--accent); background:var(--accentbg); }
  .tile .badge-new { display:inline-block; margin-bottom:8px; padding:2px 8px; border-radius:999px;
                     background:var(--accent); color:#fff; font-size:10px; font-weight:700;
                     letter-spacing:.02em; text-transform:uppercase; }
  .tile .attach-note { margin-top:8px; font-size:11px; color:var(--accent); font-weight:600; }

  .empty { grid-column:1/-1; padding:8px 2px; color:var(--sub); font-size:13px; }

  /* Signed-out call-to-action, shown in the body instead of the accounts grid. Centered via
     margin:auto (not height:100%, which overflowed the padded #scroll and forced a scrollbar). */
  #signedOut { display:none; flex-direction:column; align-items:center; justify-content:center;
               text-align:center; gap:8px; margin:auto; color:var(--sub); }
  #signedOut .cta-logo { width:56px; height:56px; border-radius:14px; object-fit:contain; opacity:.9; margin-bottom:6px; }
  #signedOut .cta-title { font-size:17px; font-weight:600; color:var(--fg); }
  #signedOut .cta-sub { font-size:13px; max-width:360px; line-height:1.5; }
  #signedOut .cta-sub strong { color:var(--fg); }

  /* Always present, and deliberately not an export: this is the one action that has nothing to do
     with the running game, so it does not belong on a tile. */
  #actionBar { flex:none; display:flex; gap:8px; padding:10px 16px; border-top:1px solid var(--line); background:var(--card); }
  #openSite { flex:1 1 auto; padding:11px 14px; border:1px solid var(--line); border-radius:10px;
                background:transparent; color:var(--fg); cursor:pointer; font-family:inherit;
                font-size:13px; font-weight:600; transition:background .12s; }
  #openSite:hover { background:var(--panel); }
  #feedbackBtn { flex:none; padding:11px 16px; border:1px solid var(--line); border-radius:10px;
                 background:transparent; color:var(--fg); cursor:pointer; font-family:inherit;
                 font-size:13px; font-weight:600; transition:background .12s; }
  #feedbackBtn:hover:not(:disabled) { background:var(--panel); }
  #feedbackBtn:disabled { opacity:.5; cursor:default; }

  /* Feedback dialog: an in-page modal, so it looks like the rest of the app rather than a WinForms box. */
  #fbOverlay { display:none; position:fixed; inset:0; z-index:50; background:rgba(0,0,0,.45);
               align-items:center; justify-content:center; padding:16px; }
  #fbOverlay.open { display:flex; }
  #fbCard { width:100%; max-width:460px; background:var(--card); border:1px solid var(--line); border-radius:14px;
            box-shadow:0 16px 40px rgba(0,0,0,.3); padding:18px; display:flex; flex-direction:column; gap:12px; }
  #fbCard h2 { margin:0; font-size:16px; }
  #fbCard .sub { font-size:12px; color:var(--sub); line-height:1.5; margin-top:-6px; }
  #fbCats { display:flex; gap:6px; flex-wrap:wrap; }
  #fbCats button { padding:5px 12px; border:1px solid var(--line); border-radius:999px; background:none;
                   color:var(--sub); font-family:inherit; font-size:12px; font-weight:600; cursor:pointer; }
  #fbCats button.on { background:var(--fg); border-color:var(--fg); color:var(--bg); }
  #fbText { width:100%; min-height:120px; resize:vertical; padding:9px 10px; border:1px solid var(--line);
            border-radius:8px; background:var(--bg); color:var(--fg); font-family:inherit; font-size:13px; line-height:1.45; }
  #fbCard .row { display:flex; align-items:center; justify-content:space-between; gap:8px; font-size:12px; color:var(--sub); }
  #fbCard label { display:flex; align-items:center; gap:6px; cursor:pointer; }
  /* Says what the tick box and Copy log actually do: both hand over the same log, in different ways. */
  #fbCard .hint { margin:-4px 0 0; padding-left:20px; font-size:11.5px; line-height:1.5; color:var(--mut); }
  #fbCard .hint b { color:var(--sub); font-weight:600; }
  #fbErr { display:none; font-size:12px; font-weight:600; color:var(--bad); }
  #fbCard .btns { display:flex; justify-content:flex-end; gap:8px; }
  /* Pushed to the left of Cancel/Send: a side action, not a way to close the dialog. */
  #fbCard .btns #copyLog { margin-right:auto; border:1px solid var(--line); background:none; color:var(--sub); }
  #fbCard .btns #copyLog:hover { color:var(--fg); }
  #fbCard .btns button { padding:8px 16px; border-radius:8px; font-family:inherit; font-size:13px; font-weight:600; cursor:pointer; }
  #fbCancel { border:1px solid var(--line); background:none; color:var(--fg); }
  #fbSend { border:none; background:var(--accent); color:#fff; }
  #fbSend:disabled { opacity:.55; cursor:default; }

  /* Edit alias dialog (same shape as #fbOverlay). */
  #aliasOverlay { display:none; position:fixed; inset:0; z-index:50; background:rgba(0,0,0,.45);
                  align-items:center; justify-content:center; padding:16px; }
  #aliasOverlay.open { display:flex; }
  #aliasCard { width:100%; max-width:440px; background:var(--card); border:1px solid var(--line); border-radius:14px;
               box-shadow:0 16px 40px rgba(0,0,0,.3); padding:18px; display:flex; flex-direction:column; gap:12px; }
  #aliasCard h2 { margin:0; font-size:16px; }
  #aliasCard .sub { font-size:12px; color:var(--sub); line-height:1.5; margin-top:-6px; }
  #aliasCard label { display:block; font-size:12px; font-weight:600; color:var(--fg); margin-bottom:5px; }
  #aliasInput { width:100%; padding:8px 10px; border:1px solid var(--line); border-radius:8px;
                background:var(--bg); color:var(--fg); font-family:inherit; font-size:13px; }
  #aliasInput:disabled { opacity:.6; }
  #aliasCard .row { display:flex; align-items:center; justify-content:space-between; gap:8px; font-size:11.5px; color:var(--mut); }
  #aliasNote { display:none; padding:8px 10px; border-radius:8px; border:1px solid var(--line);
               background:var(--panel); font-size:11.5px; line-height:1.45; color:var(--sub); }
  #aliasNote b { color:var(--fg); }
  #aliasErr { display:none; font-size:12px; font-weight:600; color:var(--bad); }
  #aliasCard .btns { display:flex; justify-content:flex-end; gap:8px; }
  #aliasCard .btns #aliasClear { display:none; margin-right:auto; border:1px solid var(--line); background:none; color:var(--sub); }
  #aliasCard .btns #aliasClear:hover:not(:disabled) { color:var(--fg); }
  #aliasCard .btns button { padding:8px 14px; border-radius:8px; font-family:inherit; font-size:13px; font-weight:600; cursor:pointer; }
  #aliasCancel { border:1px solid var(--line); background:none; color:var(--fg); }
  #aliasSave { border:none; background:var(--accent); color:#fff; }
  #aliasSave:disabled, #aliasClear:disabled, #aliasCancel:disabled { opacity:.55; cursor:default; }

  #console { flex:none; border-top:1px solid var(--line); background:var(--panel); }
  #consoleHdr { display:flex; align-items:center; gap:8px; padding:8px 16px; cursor:pointer;
                font-size:12px; color:var(--sub); }
  /* Always a plain-language line (renderLog skips diagnostics here), so it reads as prose, not code. */
  #consoleHdr .last { color:var(--fg); overflow:hidden;
                      text-overflow:ellipsis; white-space:nowrap; flex:1; }
  #consoleHdr .chev { color:var(--mut); }
  /* The detail switch lives on the header because that is where the noise is: a player who finds the
     log too technical is already looking at it. Off by default — see MainForm's Log(detail:). */
  #logDetail { flex:none; padding:2px 9px; border:1px solid var(--line); border-radius:999px;
               background:none; color:var(--sub); font-family:inherit; font-size:11px; cursor:pointer; }
  #logDetail.on { background:var(--accent); border-color:var(--accent); color:#fff; }
  #consoleBody { display:none; max-height:150px; overflow:auto; padding:6px 16px 12px;
                 font-size:12px; line-height:1.55; }
  #console.open #consoleBody { display:block; }
  #consoleBody .ln { color:var(--sub); white-space:pre-wrap; word-break:break-word; }
  /* Diagnostics stay monospace — they are addresses and timings, and columns help there. */
  #consoleBody .ln.detail { color:var(--mut); font-family:'Consolas', ui-monospace, monospace; }
</style></head>
<body>
  <div id='topbar'>
    <div id='brand'><img id='logo' src='__LOGO_SRC__' alt=''><span>RSL Companion</span><span id='ver'></span></div>
    <div id='env'><span class='label'></span><span class='host'></span></div>
    <div id='pill'><span class='dot'></span><span class='txt'></span></div>
    <button id='help' type='button' aria-haspopup='menu' aria-expanded='false' aria-controls='helpMenu'><span>Actions</span><svg class='chev' viewBox='0 0 10 10' aria-hidden='true'><path d='M1.5 3.5 5 7l3.5-3.5' fill='none' stroke='currentColor' stroke-width='1.6' stroke-linecap='round' stroke-linejoin='round'/></svg></button>
    <div id='helpMenu' role='menu'></div>
    <button id='signin' type='button'>Sign In</button>
    <button id='account' type='button' aria-label='Account'><span id='accountAvatar'></span></button>
    <div id='winctl'>
      <button id='wmin' type='button' aria-label='Minimize' title='Minimize'><svg viewBox='0 0 10 10'><path d='M0 5.5h10' stroke='currentColor' stroke-width='1'/></svg></button>
      <button id='wmax' type='button' aria-label='Maximize' title='Maximize'><svg viewBox='0 0 10 10'><rect x='.5' y='.5' width='9' height='9' fill='none' stroke='currentColor' stroke-width='1'/></svg></button>
      <button id='wclose' type='button' aria-label='Close' title='Close'><svg viewBox='0 0 10 10'><path d='M.5.5l9 9M9.5.5l-9 9' stroke='currentColor' stroke-width='1'/></svg></button>
    </div>
    <div id='accountMenu'>
      <div class='am-head'>
        <span class='am-avatar'></span>
        <div style='min-width:0'>
          <div class='am-name'></div>
          <div class='am-email'></div>
        </div>
      </div>
      <div class='am-sep'></div>
      <button id='refresh' type='button' class='am-item'>Refresh accounts</button>
      <div class='am-sep'></div>
      <button id='signout' type='button' class='am-item'>Sign out</button>
    </div>
  </div>
  <div id='updateBanner' class='banner'><span class='txt'></span><a class='alt'></a></div>
  <div id='noticeBanner' class='notice-banner'><span class='txt'></span><button type='button' class='close' aria-label='Dismiss'>&times;</button></div>

  <div id='scroll'>
    <div id='signedOut'>
      <img class='cta-logo' src='__LOGO_SRC__' alt=''>
      <div class='cta-title'>Sign in to RSL Companion</div>
      <div class='cta-sub'>Use the <strong>Sign In</strong> button in the top-right to view the accounts linked to your profile and sync your Raid data.</div>
    </div>
    <div id='secHdr'><span class='lbl'>Your accounts</span><span class='right'><span class='cnt'></span><button id='refreshBtn' type='button' title='Reload your accounts from RSL Companion'>Refresh</button></span></div>
    <div id='grid'></div>
  </div>

  <div id='actionBar'><button id='openSite' type='button'>Open RSL Companion</button><button id='feedbackBtn' type='button'>Send feedback</button></div>

  <div id='console'>
    <div id='consoleHdr'><span style='opacity:.7'>Activity</span><span class='last'></span><button id='logDetail' type='button'>Details</button><span class='chev'>&#9650;</span></div>
    <div id='consoleBody'></div>
  </div>

  <div id='fbOverlay'>
    <div id='fbCard' role='dialog' aria-modal='true' aria-labelledby='fbTitle'>
      <h2 id='fbTitle'>Send feedback</h2>
      <div class='sub'>Tell us how the uploader is working for you — a problem, an idea, anything. It goes straight to the RSL Companion team.</div>
      <div id='fbCats'>
        <button type='button' data-cat='bug'>Problem</button>
        <button type='button' data-cat='feature'>Idea</button>
        <button type='button' data-cat='general'>Other</button>
      </div>
      <textarea id='fbText' maxlength='2000' placeholder='What happened, or what would you like to see?'></textarea>
      <div class='row'>
        <label><input type='checkbox' id='fbLog' checked> Include the activity log from my last run</label>
        <span id='fbCount'></span>
      </div>
      <div class='hint'>
        <b>Tick box:</b> sends the whole log of your last run, such as <b>Update user data</b>, with
        your message, so we can see what went wrong. It holds only what the Activity panel shows.<br>
        <b>Always sent:</b> your RSL Companion account, the Raid account you're playing, and your app,
        Raid and Windows versions, so we can find you and your data if we need to follow up.<br>
        <b>Copy log:</b> puts the same log on your clipboard, for pasting into Discord or an email. It
        doesn't send anything.
      </div>
      <div id='fbErr'></div>
      <div class='btns'><button id='copyLog' type='button' title='Copy the activity from your last run to the clipboard, to paste into Discord or an email'>Copy log</button><button id='fbCancel' type='button'>Cancel</button><button id='fbSend' type='button'>Send</button></div>
    </div>
  </div>

  <div id='aliasOverlay'>
    <div id='aliasCard' role='dialog' aria-modal='true' aria-labelledby='aliasTitle'>
      <h2 id='aliasTitle'>Edit account alias</h2>
      <div id='aliasSub' class='sub'></div>
      <div>
        <label for='aliasInput'>Custom display name (alias)</label>
        <input id='aliasInput' type='text' maxlength='32' autocomplete='off' placeholder='e.g. Main Account, Alt #2…' />
      </div>
      <div class='row'>
        <span>Replaces the real Raid name on RSL Companion and removes older backups holding it.</span>
        <span id='aliasCount'>0 / 32</span>
      </div>
      <div id='aliasNote'><b>Turning off alias:</b> the current custom name stays visible until the next <b>Update user data</b> restores the original Raid account name.</div>
      <div id='aliasErr'></div>
      <div class='btns'>
        <button id='aliasClear' type='button'>Turn off alias</button>
        <button id='aliasCancel' type='button'>Cancel</button>
        <button id='aliasSave' type='button'>Save alias</button>
      </div>
    </div>
  </div>

<script>
  var state = { signedIn:false, user:null, status:null, update:null, notice:null, accounts:[], identifiedUserId:null, detected:null, busy:false, busyKind:null, exportAvailable:false, frontendUrl:null, logDetail:false, isAdmin:false };
  var logLines = [];
  var $ = function(id){ return document.getElementById(id); };
  function esc(s){ return (s||'').replace(/[&<>]/g, function(c){ return {'&':'&amp;','<':'&lt;','>':'&gt;'}[c]; }); }
  function initials(s){ s=(s||'').trim(); if(!s) return '?'; var p=s.split(/\s+/); return (p.length>1 ? p[0][0]+p[1][0] : s.slice(0,2)).toUpperCase(); }

  // The last-synced wording, computed from the raw instant every time it is rendered.
  // Deliberately not precomputed on the C# side: a relative label is only correct at the moment it is
  // written, and the tiles are rebuilt far less often than the clock moves.
  function syncLabel(iso) {
    var t = Date.parse(iso);
    if (isNaN(t)) return '';
    var d = new Date(t), now = new Date(), mins = (now - d) / 60000;
    if (mins < 0) return d.toLocaleDateString(undefined, { month:'short', day:'numeric', year:'numeric' });
    if (mins < 1) return 'just now';
    if (mins < 60) return Math.floor(mins) + ' min ago';
    var sameDay = function(a, b){ return a.toDateString() === b.toDateString(); };
    if (sameDay(d, now)) return 'today at ' + d.toLocaleTimeString(undefined, { hour:'numeric', minute:'2-digit' });
    var yesterday = new Date(now.getTime()); yesterday.setDate(yesterday.getDate() - 1);
    if (sameDay(d, yesterday)) return 'yesterday at ' + d.toLocaleTimeString(undefined, { hour:'numeric', minute:'2-digit' });
    if (mins < 60 * 24 * 7) return Math.floor(mins / 1440) + ' days ago';
    return d.toLocaleDateString(undefined, { month:'short', day:'numeric', year:'numeric' });
  }

  // Retexts the existing labels rather than re-rendering the grid: a rebuild every half-minute would
  // throw away the button the user may be reaching for.
  function tickSyncLabels() {
    var nodes = document.querySelectorAll('#grid .synced[data-sync]');
    for (var i = 0; i < nodes.length; i++)
      nodes[i].textContent = 'Last synced ' + syncLabel(nodes[i].getAttribute('data-sync'));
  }
  setInterval(tickSyncLabels, 30000);

  function liveSelection() {
    if (state.detected) return { userId: state.detected.userId, kind: 'add' };
    if (state.identifiedUserId != null) return { userId: state.identifiedUserId, kind: 'update' };
    return null;
  }

  // Rebuilt on every state push from state.helpMenu; a toggle carries a tick column so labels line up.
  function renderHelpMenu() {
    var m = $('helpMenu'), items = state.helpMenu || [];
    var anyCheck = items.some(function(i){ return !i.group && i.checked !== null && i.checked !== undefined; });
    m.textContent = '';
    var head = document.createElement('div'); head.className = 'hm-head'; head.textContent = 'Uploader actions';
    m.appendChild(head);
    var groupRow = null;
    items.forEach(function(i, idx){
      if (i.group) {
        if (!groupRow || groupRow.dataset.group !== i.group) {
          groupRow = document.createElement('div'); groupRow.className = 'hm-group'; groupRow.dataset.group = i.group;
          groupRow.setAttribute('role', 'group'); groupRow.setAttribute('aria-label', i.group);
          var gl = document.createElement('span'); gl.className = 'hm-glabel'; gl.textContent = i.group;
          var gc = document.createElement('span'); gc.className = 'hm-chips';
          groupRow.appendChild(gl); groupRow.appendChild(gc); m.appendChild(groupRow);
        }
        var chip = document.createElement('button');
        chip.type = 'button'; chip.className = 'hm-chip' + (i.checked ? ' on' : ''); chip.disabled = !i.enabled;
        chip.setAttribute('role', 'menuitemradio'); chip.setAttribute('aria-checked', i.checked ? 'true' : 'false');
        chip.textContent = i.label;
        // The menu stays open, so the effect of a choice is visible while the others are one click away.
        chip.onclick = function(e){ e.stopPropagation(); if (!i.checked) window.chrome.webview.postMessage({ type:'menu', id:i.id }); };
        groupRow.lastChild.appendChild(chip);
        return;
      }
      groupRow = null;
      if (i.sep) {
        if (idx > 0 && idx < items.length - 1 && !items[idx - 1].sep) {
          var s = document.createElement('div'); s.className = 'hm-sep'; m.appendChild(s);
        }
        return;
      }
      var b = document.createElement('button');
      b.type = 'button'; b.className = 'hm-item'; b.disabled = !i.enabled;
      b.setAttribute('role', i.checked === null || i.checked === undefined ? 'menuitem' : 'menuitemcheckbox');
      if (anyCheck) {
        var c = document.createElement('span'); c.className = 'hm-check'; c.textContent = i.checked ? '✓' : '';
        b.appendChild(c);
        if (i.checked !== null && i.checked !== undefined) b.setAttribute('aria-checked', i.checked ? 'true' : 'false');
      }
      b.appendChild(document.createTextNode(i.label));
      b.onclick = function(){ closeHelpMenu(); window.chrome.webview.postMessage({ type:'menu', id:i.id }); };
      m.appendChild(b);
    });
    $('help').style.display = items.length ? 'inline-flex' : 'none';
  }

  function renderTopbar() {
    renderHelpMenu();
    var signin = $('signin'), account = $('account');
    if (state.signedIn) {
      signin.style.display = 'none';
      account.style.display = 'inline-flex';
      var name = state.user || state.userEmail || 'Signed in';
      var email = (state.user && state.userEmail) ? state.userEmail : (state.user ? '' : '');
      $('accountAvatar').textContent = initials(state.user || state.userEmail);
      document.querySelector('#accountMenu .am-avatar').textContent = initials(state.user || state.userEmail);
      document.querySelector('#accountMenu .am-name').textContent = name;
      document.querySelector('#accountMenu .am-email').textContent = email;
    } else {
      signin.style.display = 'inline-block';
      account.style.display = 'none';
      closeAccountMenu();
    }
    var env = $('env');
    if (state.environment) {
      env.style.display = 'inline-flex';
      env.querySelector('.label').textContent = state.environment.label;
      env.querySelector('.host').textContent = state.environment.host;
      env.title = 'Signed in to ' + state.environment.host + ' - uploads go there, not to rslcompanion.com';
    } else {
      env.style.display = 'none';
    }
    var pill = $('pill');
    if (state.status) {
      pill.style.display = 'inline-flex';
      pill.className = state.status.kind;
      pill.querySelector('.txt').textContent = state.status.text || '';
    } else {
      pill.style.display = 'none';
    }
  }

  // The update banner is a button, not a link: clicking it downloads the new version, and clicking it
  // again once that finishes restarts into it. While the download runs it carries the percentage and
  // stops accepting clicks ('working'), so a second click can't start a second download over the
  // first — but the 'downloaded, restart to install' text that follows is an offer, and stays live.
  //
  // A download that failed reports itself here too, with 'updateLink' as the manual way out. That is
  // the whole reason it lives in the banner: the banner is where the update was promised and where the
  // retry still is, so the failure and both answers to it are in one place.
  function renderBanners() {
    var ub = $('updateBanner');
    if (state.update) {
      ub.style.display = 'block';
      ub.classList.toggle('working', !!state.updateStatus && !state.updateClickable);
      ub.querySelector('.txt').textContent = state.updateStatus
        ? state.updateStatus
        : 'A new version (' + esc(state.update.version) + ') is available — click to update';
      var alt = ub.querySelector('.alt');
      alt.style.display = state.updateLink ? 'inline' : 'none';
      alt.textContent = state.updateLink ? state.updateLink.text : '';
    }
    else ub.style.display = 'none';
    var nb = $('noticeBanner');
    if (state.notice) { nb.style.display = 'flex'; nb.querySelector('.txt').textContent = state.notice; }
    else nb.style.display = 'none';
  }

  // Gear (slots 1-6) and accessories (slots 7-9) are the game's two separate counters, and the server
  // counts them separately too - so this says 'gear', not 'artifacts'. The old label was 'artifacts'
  // on the belief that artifactCount spanned both; it hasn't since schema 10, and the missing half is
  // not a rounding error (2,851 gear vs 2,969 accessories on the reference account). accessoryCount
  // is omitted rather than shown as 0 when the server didn't send it. See docs/export-schema.md.
  function tileMeta(a) {
    var meta = ""<span>"" + a.heroCount + "" champions</span><span>"" + a.artifactCount + "" gear</span>"";
    if (a.accessoryCount !== null && a.accessoryCount !== undefined)
      meta += ""<span>"" + a.accessoryCount + "" accessories</span>"";
    return ""<div class='meta'>"" + meta + ""</div>"";
  }

  // The Shared / Not shared switch, with which grants are on in its hover text. a.sharing is null
  // only when the server couldn't say, and then the tile shows nothing about sharing.
  function tileSharing(a) {
    var s = a.sharing;
    if (!s) return '';
    var lines;
    if (s.shared) {
      lines = ['Shared'];
      if (s.public) lines.push('Anyone can find it by name');
      if (s.clan !== null && s.clan !== undefined) lines.push(s.clan ? 'Clan: ' + s.clan : 'Clan members can find it');
      if (s.link) lines.push('Share link is on');
      lines.push(s.editing ? 'Viewers can edit' : 'Read-only');
      if (s.viewers > 0) lines.push(s.viewers + (s.viewers === 1 ? ' viewer' : ' viewers'));
    } else {
      lines = ['Not shared: only you can see this account'];
    }
    lines.push('', 'Click to open the sharing settings on RSL Companion');
    var tip = lines.map(function(l) { return esc(l).replace(/'/g, '&#39;'); }).join('&#10;');
    return ""<button type='button' class='shared"" + (s.shared ? ' on' : '') + ""' role='switch' aria-checked='"" + !!s.shared + ""'""
      + "" data-url='"" + esc(s.url).replace(/'/g, '&#39;') + ""' title='"" + tip + ""'>""
      + ""<span class='track'></span><span class='txt'>"" + (s.shared ? 'Shared' : 'Not shared') + ""</span></button>"";
  }

  // The action row for the tile the running game is on. 'add' = the game is on an account that is
  // not imported yet, so the button imports it; 'update' refreshes an account the server already
  // knows. Same export either way — the server create-or-updates by the in-game id in the payload.
  //
  // Raid can hold an account frozen at a sign-out (state.status.kind === 'signedOut') without this
  // app's own poll re-deciding identified/detected underneath it, so the tile can still be showing
  // here after the game stopped being readable. The button must not promise an export that would
  // just fail with ""Raid is signed out"" — it disables and says so instead.
  function tileActions(kind) {
    if (!state.exportAvailable) return '';
    var raidSignedOut = !!state.status && state.status.kind === 'signedOut';
    var dataBusy = state.busyKind === 'export';
    var dis = (state.busy || raidSignedOut) ? ' disabled' : '';
    var label = raidSignedOut
      ? 'Re-login to export data'
      : (dataBusy ? 'Updating…' : (kind === 'add' ? 'Add this game account' : 'Update user data'));
    return ""<div class='actions'>""
      + ""<button id='btnData' type='button' class='btn "" + (kind === 'add' ? 'add' : 'update') + ""'"" + dis + "">""
      + label
      + ""</button></div>"";
  }

  function renderGrid(sel) {
    var grid = $('grid');
    grid.innerHTML = '';

    if (state.detected) {
      var d = document.createElement('div');
      d.className = 'tile detected selected';
      d.innerHTML = ""<div class='badge-new'>New game account</div>""
        + ""<div class='name'>"" + esc(state.detected.name) + ""</div>""
        + ""<div class='meta'><span>Open in Raid now</span><span class='wrap'>Not in your RSL Companion profile yet</span></div>""
        + ""<div class='attach-note'>Can be added to your RSL Companion profile</div>""
        + tileActions('add');
      grid.appendChild(d);
    }

    var sec = $('secHdr');
    // Shown with no accounts too: refreshing is how an account imported on the site turns up here.
    sec.style.display = 'flex';
    sec.querySelector('.cnt').textContent = state.accounts.length
      ? state.accounts.length + (state.accounts.length === 1 ? ' profile' : ' profiles') : '';
    $('refreshBtn').disabled = !!state.busy;

    if (!state.accounts.length) {
      if (!state.detected) {
        var empty = document.createElement('div');
        empty.className = 'empty';
        empty.textContent = 'No accounts in your profile.';
        grid.appendChild(empty);
      }
      return;
    }

    state.accounts.forEach(function(a) {
      var el = document.createElement('div');
      el.className = 'tile'
        + (a.userId === state.identifiedUserId ? ' identified' : '')
        + (sel && sel.kind === 'update' && a.userId === sel.userId ? ' selected' : '');
      var aliasIcon = ""<svg viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='2.2' stroke-linecap='round' stroke-linejoin='round' aria-hidden='true'><path d='M12 20h9'/><path d='M16.5 3.5a2.12 2.12 0 1 1 3 3L7 19l-4 1 1-4Z'/></svg>"";
      var aliasControl = a.sharedWithMe
        ? (a.isAliased ? ""<span class='alias-badge' title='Custom privacy alias is active'>Alias</span>"" : '')
        : (""<button type='button' class='alias-btn"" + (a.isAliased ? ' on' : '') + ""' data-alias='"" + a.userId + ""'""
          + (state.busy ? ' disabled' : '') + "" title='""
          + (a.isAliased ? 'Privacy alias is active — click to edit or turn off' : 'Set a privacy alias for this account')
          + ""'>"" + aliasIcon + (a.isAliased ? 'Alias' : 'Set alias') + ""</button>"");
      var html = ""<div class='head'><div class='avatar'>"" + esc(initials(a.name)) + ""</div><div class='who'><div class='name-row'><span class='name'>"" + esc(a.name) + ""</span>"" + aliasControl + ""</div>"";
      html += a.clanName ? (""<div class='clan'>"" + esc(a.clanName) + ""</div>"") : '';
      html += tileSharing(a) + ""</div>"";
      html += ""</div>"" + tileMeta(a);
      html += ""<div class='foot'>"";
      if (a.lastSync) html += ""<div class='synced' data-sync='"" + esc(a.lastSync) + ""'>Last synced "" + esc(syncLabel(a.lastSync)) + ""</div>"";
      html += ""<button type='button' class='remove' data-remove='"" + a.userId + ""'""
        + (state.busy ? ' disabled' : '') + "" title='""
        + (a.sharedWithMe ? 'Remove this shared account from your list. Its owner&#39;s data is not touched.' : 'Delete this account&#39;s data from RSL Companion')
        + ""'>"" + (a.sharedWithMe ? 'Unlink' : 'Remove') + ""</button></div>"";
      if (sel && sel.kind === 'update' && a.userId === sel.userId) html += tileActions('update');
      el.innerHTML = html;
      grid.appendChild(el);
    });
  }

  var chromeBg = null;
  function applyTheme() {
    var t = state.theme;
    if (t && t !== 'system') document.documentElement.setAttribute('data-theme', t);
    else if (t === 'system') document.documentElement.removeAttribute('data-theme');
    reportChrome();
  }
  // The window's top resize strip is native and sits right above the top bar: keep it the bar's colour.
  function reportChrome() {
    var bg = getComputedStyle($('topbar')).backgroundColor;
    if (bg !== chromeBg) { chromeBg = bg; window.chrome.webview.postMessage({ type:'chrome', bg:bg }); }
  }
  if (window.matchMedia) window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', reportChrome);
  var maxIcon = ""<rect x='.5' y='.5' width='9' height='9' fill='none' stroke='currentColor' stroke-width='1'/>"";
  var restoreIcon = ""<path d='M2.5 2.5V.5h7v7h-2' fill='none' stroke='currentColor' stroke-width='1'/><rect x='.5' y='2.5' width='7' height='7' fill='none' stroke='currentColor' stroke-width='1'/>"";
  var shownMax = null;
  function renderWindowButtons() {
    $('ver').textContent = state.version ? 'v' + state.version : '';
    if (shownMax === !!state.maximized) return;
    shownMax = !!state.maximized;
    var b = $('wmax'), label = shownMax ? 'Restore' : 'Maximize';
    b.querySelector('svg').innerHTML = shownMax ? restoreIcon : maxIcon;
    b.title = label; b.setAttribute('aria-label', label);
  }
  ['min', 'max', 'close'].forEach(function(op){
    $('w' + op).onclick = function(){ window.chrome.webview.postMessage({ type:'window', op:op }); };
  });

  function render() {
    applyTheme();
    renderWindowButtons();
    var sel = liveSelection();
    // Feedback goes to the signed-in user's own inbox entry, so it needs a session.
    var fb = $('feedbackBtn');
    fb.disabled = !state.signedIn;
    fb.title = state.signedIn ? '' : 'Sign in to send feedback';
    if (!state.signedIn) { fbSending = false; $('fbOverlay').classList.remove('open'); aliasSaving = false; aliasUserId = null; $('aliasOverlay').classList.remove('open'); }
    renderTopbar();
    renderBanners();
    if (!state.signedIn) {
      // Signed out: show the sign-in prompt instead of the accounts grid. The RSL Companion link stays
      // — it is a website, not an export, and works without a session.
      $('signedOut').style.display = 'flex';
      $('secHdr').style.display = 'none';
      $('grid').innerHTML = '';
      return;
    }
    $('signedOut').style.display = 'none';
    renderGrid(sel);
  }

  // Diagnostic lines are always kept, only hidden — flipping Details on has to explain the run that
  // just happened, not start a new one. The collapsed header always summarises with a plain line, so
  // a user with Details off never sees an engine address there either.
  function visibleLog() {
    return state.logDetail ? logLines : logLines.filter(function(l){ return !l.detail; });
  }

  function renderLog() {
    var shown = visibleLog();
    var plain = logLines.filter(function(l){ return !l.detail; });
    var last = plain.length ? plain[plain.length - 1] : '';
    $('consoleHdr').querySelector('.last').textContent = last ? last.line : '';
    $('logDetail').classList.toggle('on', !!state.logDetail);
    // Diagnostics are an admin tool: for everyone else the switch does not exist, and MainForm does
    // not even send them the lines.
    $('logDetail').style.display = state.isAdmin ? '' : 'none';
    var body = $('consoleBody');
    body.innerHTML = shown.map(function(l){
      return ""<div class='ln"" + (l.detail ? "" detail"" : """") + ""'>"" + esc(l.line) + ""</div>"";
    }).join('');
    body.scrollTop = body.scrollHeight;
  }

  $('consoleHdr').onclick = function(){ $('console').classList.toggle('open'); };
  $('logDetail').onclick = function(e){
    // Stops the header's collapse handler: the toggle sits inside the row that opens the console, and
    // turning details on should never also close the thing you turned them on to read.
    e.stopPropagation();
    window.chrome.webview.postMessage({ type:'logDetail', detail: !state.logDetail });
  };
  $('copyLog').onclick = function(){ window.chrome.webview.postMessage({ type:'copyLog' }); };
  var copyTimer = null;
  function showCopyResult(text) {
    var b = $('copyLog');
    b.textContent = text;
    clearTimeout(copyTimer);
    copyTimer = setTimeout(function(){ b.textContent = 'Copy log'; }, 2000);
  }

  // ── Feedback dialog ──
  // 2000 is the server's cap on the message. The log no longer shares it: MainForm sends it in its
  // own field, whole.
  var fbCat = 'bug', fbSending = false;
  function fbSetCat(c) {
    fbCat = c;
    var bs = $('fbCats').querySelectorAll('button');
    for (var i = 0; i < bs.length; i++) bs[i].classList.toggle('on', bs[i].getAttribute('data-cat') === c);
    // The log only helps explain a problem: default it on for those and off otherwise.
    $('fbLog').checked = c === 'bug';
  }
  function fbUpdate() {
    var n = $('fbText').value.trim().length;
    $('fbCount').textContent = $('fbText').value.length + ' / 2000';
    $('fbSend').disabled = fbSending || n < 5;
    $('fbSend').textContent = fbSending ? 'Sending…' : 'Send';
  }
  function fbErr(msg) { var e = $('fbErr'); e.textContent = msg || ''; e.style.display = msg ? 'block' : 'none'; }
  function openFeedback() {
    if (!state.signedIn) return;
    fbSending = false; fbErr(''); fbSetCat(fbCat); fbUpdate();
    $('fbOverlay').classList.add('open');
    $('fbText').focus();
  }
  function closeFeedback() { if (fbSending) return; $('fbOverlay').classList.remove('open'); }
  $('feedbackBtn').onclick = openFeedback;
  $('fbCats').onclick = function(e){ var c = e.target.getAttribute && e.target.getAttribute('data-cat'); if (c) fbSetCat(c); };
  $('fbText').oninput = fbUpdate;
  $('fbCancel').onclick = closeFeedback;
  $('fbOverlay').onclick = function(e){ if (e.target === $('fbOverlay')) closeFeedback(); };
  document.addEventListener('keydown', function(e){ if (e.key === 'Escape' && $('fbOverlay').classList.contains('open')) closeFeedback(); });
  $('fbSend').onclick = function(){
    var text = $('fbText').value.trim();
    if (text.length < 5 || fbSending) return;
    fbSending = true; fbErr(''); fbUpdate();
    window.chrome.webview.postMessage({ type:'feedback', category: fbCat, message: text, includeLog: $('fbLog').checked });
  };
  function feedbackResult(m) {
    fbSending = false;
    if (m.ok) {
      $('fbText').value = '';
      $('fbOverlay').classList.remove('open');
    } else {
      fbErr(m.message);
    }
    fbUpdate();
  }

  // ── Edit alias dialog ──
  var aliasUserId = null, aliasIsAliased = false, aliasSaving = false;
  function aliasErr(msg) { var e = $('aliasErr'); e.textContent = msg || ''; e.style.display = msg ? 'block' : 'none'; }
  function aliasUpdate() {
    var val = $('aliasInput').value;
    var trimmed = val.trim();
    $('aliasCount').textContent = val.length + ' / 32';
    $('aliasInput').disabled = aliasSaving;
    $('aliasCancel').disabled = aliasSaving;
    $('aliasClear').disabled = aliasSaving;
    $('aliasClear').style.display = aliasIsAliased ? 'inline-block' : 'none';
    $('aliasNote').style.display = aliasIsAliased ? 'block' : 'none';
    $('aliasSave').disabled = aliasSaving || trimmed.length === 0 || trimmed.length > 32;
    $('aliasSave').textContent = aliasSaving ? 'Saving…' : 'Save alias';
  }
  function openAlias(userId) {
    if (!state.signedIn || state.busy) return;
    var acc = (state.accounts || []).filter(function(x){ return x.userId === userId && !x.sharedWithMe; })[0];
    if (!acc) return;
    aliasUserId = acc.userId;
    aliasIsAliased = !!acc.isAliased;
    aliasSaving = false;
    aliasErr('');
    $('aliasSub').textContent = 'Account #' + acc.userId + ' — currently shown as ' + acc.name + (acc.isAliased ? ' (Alias).' : '.');
    $('aliasInput').value = acc.isAliased ? acc.name : '';
    aliasUpdate();
    $('aliasOverlay').classList.add('open');
    $('aliasInput').focus();
    $('aliasInput').select();
  }
  function closeAlias() { if (aliasSaving) return; $('aliasOverlay').classList.remove('open'); }
  function submitAlias() {
    var alias = $('aliasInput').value.trim();
    if (aliasSaving || aliasUserId === null || alias.length === 0 || alias.length > 32) return;
    aliasSaving = true; aliasErr(''); aliasUpdate();
    window.chrome.webview.postMessage({ type:'saveAlias', userId: aliasUserId, alias: alias });
  }
  $('aliasInput').oninput = aliasUpdate;
  $('aliasInput').onkeydown = function(e){ if (e.key === 'Enter') { e.preventDefault(); submitAlias(); } };
  $('aliasSave').onclick = submitAlias;
  $('aliasClear').onclick = function(){
    if (aliasSaving || aliasUserId === null || !aliasIsAliased) return;
    aliasSaving = true; aliasErr(''); aliasUpdate();
    window.chrome.webview.postMessage({ type:'clearAlias', userId: aliasUserId });
  };
  $('aliasCancel').onclick = closeAlias;
  $('aliasOverlay').onclick = function(e){ if (e.target === $('aliasOverlay')) closeAlias(); };
  document.addEventListener('keydown', function(e){ if (e.key === 'Escape' && $('aliasOverlay').classList.contains('open')) closeAlias(); });
  function aliasResult(m) {
    aliasSaving = false;
    if (m.ok) {
      aliasUserId = null;
      $('aliasOverlay').classList.remove('open');
    } else {
      aliasErr(m.message);
    }
    aliasUpdate();
  }

  $('signin').onclick = function(){ window.chrome.webview.postMessage({ type:'signIn' }); };
  $('openSite').onclick = function(){
    if (state.frontendUrl) window.chrome.webview.postMessage({ type:'openUrl', url: state.frontendUrl });
  };
  // Delegated: the tile button is rebuilt by renderGrid on every state push, so binding it
  // directly would leave handlers on discarded nodes.
  $('grid').addEventListener('click', function(e){
    var btn = e.target && e.target.closest ? e.target.closest('button') : null;
    if (!btn || btn.disabled) return;
    if (btn.id === 'btnData') window.chrome.webview.postMessage({ type:'export' });
    else if (btn.dataset.alias) openAlias(+btn.dataset.alias);
    else if (btn.dataset.remove) window.chrome.webview.postMessage({ type:'removeAccount', userId: +btn.dataset.remove });
  });

  function closeHelpMenu(){
    $('helpMenu').classList.remove('open'); $('help').classList.remove('open');
    $('help').setAttribute('aria-expanded', 'false');
  }
  $('help').onclick = function(e){
    e.stopPropagation();
    closeAccountMenu();
    var btn = $('help'), menu = $('helpMenu');
    // Open under the trigger, right edges aligned, rather than at the bar's far edge.
    menu.style.right = Math.max(12, $('topbar').getBoundingClientRect().right - btn.getBoundingClientRect().right) + 'px';
    var open = menu.classList.toggle('open');
    btn.classList.toggle('open', open);
    btn.setAttribute('aria-expanded', open ? 'true' : 'false');
  };
  document.addEventListener('click', function(e){
    if (!$('helpMenu').contains(e.target) && e.target !== $('help')) closeHelpMenu();
  });
  document.addEventListener('keydown', function(e){ if (e.key === 'Escape') closeHelpMenu(); });
  function closeAccountMenu(){ $('accountMenu').classList.remove('open'); $('account').classList.remove('open'); }
  $('account').onclick = function(e){
    e.stopPropagation();
    closeHelpMenu();
    var open = $('accountMenu').classList.toggle('open');
    $('account').classList.toggle('open', open);
  };
  $('refresh').onclick = function(){ closeAccountMenu(); window.chrome.webview.postMessage({ type:'refresh' }); };
  $('refreshBtn').onclick = function(){ window.chrome.webview.postMessage({ type:'refresh' }); };
  // Delegated: the grid is rebuilt on every render, so a handler on the pill itself would be lost.
  $('grid').addEventListener('click', function(e) {
    var pill = e.target.closest && e.target.closest('.shared');
    if (pill && pill.dataset.url) window.chrome.webview.postMessage({ type:'openUrl', url: pill.dataset.url });
  });
  $('signout').onclick = function(){ closeAccountMenu(); window.chrome.webview.postMessage({ type:'signOut' }); };
  // Click anywhere else (or Esc) dismisses the menu.
  document.addEventListener('click', function(e){
    if (!$('accountMenu').contains(e.target) && e.target !== $('account') && !$('account').contains(e.target))
      closeAccountMenu();
  });
  document.addEventListener('keydown', function(e){ if (e.key === 'Escape') closeAccountMenu(); });
  $('updateBanner').onclick = function(){
    if (state.update && (!state.updateStatus || state.updateClickable))
      window.chrome.webview.postMessage({ type:'installUpdate' });
  };
  // Stops the click reaching the banner: the link is the *other* answer to a failed update, so taking
  // it must not also start the retry the banner underneath is offering.
  $('updateBanner').querySelector('.alt').onclick = function(e){
    e.stopPropagation();
    if (state.updateLink) window.chrome.webview.postMessage({ type:'openUrl', url:state.updateLink.url });
  };
  $('noticeBanner').querySelector('.close').onclick = function(){ window.chrome.webview.postMessage({ type:'dismissNotice' }); };

  window.chrome.webview.addEventListener('message', function(e) {
    var m = e.data;
    if (!m) return;
    if (m.type === 'state') { state = m; render(); renderLog(); }
    else if (m.type === 'purgeDetail') { logLines = logLines.filter(function(l){ return !l.detail; }); renderLog(); }
    else if (m.type === 'copyResult') showCopyResult(m.text);
    else if (m.type === 'feedbackResult') feedbackResult(m);
    else if (m.type === 'aliasResult') aliasResult(m);
    else if (m.type === 'log') { logLines.push({ line:m.line, detail:!!m.detail }); if (logLines.length > 1000) logLines.shift(); renderLog(); }
  });
  render();
  renderLog();
</script>
</body></html>";
}
