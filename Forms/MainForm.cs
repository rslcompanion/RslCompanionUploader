using System.Diagnostics;
#if EXTRACTION
using System.Text.Json;
#endif
using RslCompanionUploader.Api;
using RslCompanionUploader.Auth;
using RslCompanionUploader;

namespace RslCompanionUploader.Forms;

/// <summary>
/// Main window: a thin native shell (title bar + Help menu) hosting the whole UI as one
/// full-window WebView2 page (<see cref="AppShell"/>). "Export account" reads the running game and
/// create-or-updates the matching account, highlighting its tile.
///
/// This class stays the backend: it runs the status poll, extraction and API calls, and pushes the
/// resulting view-state into the shell. Refresh and sign out live in the shell's own account menu;
/// check for updates, recalibrate, and about stay on the native Help menu — both call straight into
/// these methods.
///
/// File-based imports (resources/champions JSON) deliberately do not live here — they belong to the
/// rslcompanion.com metadata tooling. This app's job is the live game export.
/// </summary>
public sealed partial class MainForm : Form
{
    // Registered accounts are shown only when their last sync came from this desktop app's
    // consolidated export (the extractor) — see SyncMethod.ConsolidatedJson in the RaidTools API.
    private const string UploaderSyncMethod = "ConsolidatedJson";

    private readonly AppConfig _config;
    private readonly ExtractorHandoff _handoff;
    private readonly RslCompanionApiClient _api;
    private readonly SessionManager _sessions;

    /// <summary>
    /// A one-time handoff code this process was launched with (the website's
    /// <c>rslcompanion-extractor://sync?code=…</c>). Redeemed once, on Load, then discarded — the code
    /// lives about 60 seconds and is single-use, so there is nothing to retry it with. Carries the
    /// <c>api</c> the link named, if any, still unvalidated — see <see cref="HandoffLaunch.ResolveTarget"/>.
    /// </summary>
    private HandoffLaunch? _launch;

    /// <summary>
    /// Serialises the two things that can replace the session without the user clicking anything:
    /// the startup restore, and a launch forwarded from the website while the window is open.
    /// </summary>
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    /// <summary>Actions ▸ Session security. Enabled only while signed in — it re-saves the live session.</summary>
    private ToolStripMenuItem? _sessionSecurityItem;

    /// <summary>
    /// Actions ▸ Server…, which picks the server the in-app Sign In goes to. Shown only to someone
    /// RaidTools grants <see cref="ApiTarget.DevAccessFeature"/> to, or an admin, or anyone already
    /// on a non-prod server (so there is always a way back). See <see cref="RefreshServerPickerAsync"/>.
    /// </summary>
    private ToolStripMenuItem? _serverItem;

    /// <summary>Where the in-app Sign In goes: the picked server if still allowed, else the built-in one.</summary>
    private ApiTarget PreferredTarget => ApiTarget.Preferred(_config, UserSettings.Current.ServerApiBaseUrl);

    private readonly AppShell _shell = new() { Dock = DockStyle.Fill };

    /// <summary>Hosts whatever occupies the window below the menu: the shell, or sign-in over it.</summary>
    private readonly Panel _content = new() { Dock = DockStyle.Fill };

    /// <summary>The in-window sign-in view while it is up; null the rest of the time.</summary>
    private SignInPanel? _signIn;


    // The accounts currently shown as tiles.
    private List<AccountSummary> _loadedAccounts = new();

    // Guards so live-account detection never runs twice, or while an upload/export owns the process.
    private bool _busy;

#if EXTRACTION
    // The account read out of the running game, kept separately from the imported tiles so the two
    // can be reconciled whenever either side changes (detection finishing, or the tiles reloading).
    private int? _liveUserId;
    private string? _liveName;

    /// <summary>
    /// What the status poll last observed. Reported to the user as a single line, because "is the
    /// game open" and "can we actually read the account" are separate failures that look identical
    /// from the outside — the game can be running for minutes before its account data exists.
    /// </summary>
    private enum GameState
    {
        NotRunning,       // no Raid process
        Loading,          // process is up, account data not readable yet
        Connected,        // account identified
        NeedsCalibration, // process is up, but no memory map fits this game build
        Calibrating,      // deriving a memory map for an unrecognised build (~35s, one-off)
        SignedOut         // process is up, but the account signed in on another device; its data here is frozen
    }

    private GameState _gameState = GameState.NotRunning;

    // Set while a calibration is running so the poll doesn't probe underneath it or start a second.
    private bool _calibrating;

    // The running game's build, and whether the shipped catalog covers it. Refreshed on state
    // transitions rather than every poll — it only changes when the game itself changes.
    private Engine.GameBuildInfo? _buildInfo;

    /// <summary>Actions ▸ Publish memory map: admins only (<see cref="ApplyAdminState"/>).</summary>
    private ToolStripMenuItem? _publishMapItem;

    /// <summary>
    /// Whether this is the newest uploader — null until the check succeeds. Gates auto-recalibration
    /// for an uncovered build: if the user is behind, the release they haven't installed may already
    /// cover their game, so calibrating would just repeat work a plain update fixes.
    ///
    /// <para>Three values, read two different ways. <see cref="UpdateReportPrompt"/> starts the cover
    /// flow only on <c>true</c>: unknown (check pending, offline, GitHub rate-limited) is "don't act
    /// yet", and it re-runs when the check lands. <see cref="TrySelfCalibrateAsync"/> declines only on
    /// <c>false</c>: by then a poll has already found the build uncovered, and refusing to scan
    /// because GitHub couldn't be reached would strand a user whose game and connection are both
    /// fine.</para>
    /// </summary>
    private bool? _isLatestUploader;

    /// <summary>
    /// Game builds we have already attempted to self-calibrate this session, so a build that cannot
    /// be calibrated (or where the game is only half-loaded) costs one ~35s scan rather than one
    /// every poll. Cleared only by restarting the app or asking for calibration explicitly.
    /// </summary>
    private readonly HashSet<string> _calibrationAttempted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Game builds already offered a compatibility check this session. Same bound as above and for
    /// the same reason — the offer is a modal dialog, so re-asking on a 5-second poll would make the
    /// app unusable while a build stays uncovered.
    /// </summary>
    private readonly HashSet<string> _certificationOffered = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Game builds whose local scan was skipped because a newer release is waiting in the banner.
    /// Separate from <see cref="_calibrationAttempted"/> on purpose: a deferral is not an attempt, so
    /// it must not consume the one attempt this build gets. Its only job is to keep the explanation
    /// to one line per build rather than one per poll tick.
    /// </summary>
    private readonly HashSet<string> _calibrationDeferred = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Failed setups per game build this session. One failure is usually Raid still loading; a second
    /// (the automatic try, then Actions ▸ Set up this Raid version) means this app version cannot read the
    /// build at all — see <see cref="NoteCalibrationFailure"/>.
    /// </summary>
    private readonly Dictionary<string, int> _calibrationFailures = new(StringComparer.OrdinalIgnoreCase);

    // Stops the status poll when the window closes.
    private readonly CancellationTokenSource _statusCts = new();
#endif

    internal MainForm(AppConfig config, ExtractorHandoff handoff, RslCompanionApiClient api,
                      SessionManager sessions, HandoffLaunch? launch)
    {
        _config = config;
        _handoff = handoff;
        _api = api;
        _sessions = sessions;
        _launch = launch;

        // The running version is in the title bar as well as Actions → About: "which build am I on?"
        // is the first question in almost every support thread. "RSL Companion" itself is left out —
        // the WebView2 page's own top bar already shows that brand right underneath.
        Text = $"Uploader  v{AboutForm.DisplayVersion}";
        Icon = AppIcon.Value;
        StartPosition = FormStartPosition.Manual; // ApplyStartupBounds centres it against the real work area
        // Open windowed (not maximized) and centered, at a size that shows a full row of account tiles
        // without a scrollbar. The numbers are applied in ApplyStartupBounds, which is where the
        // monitor's DPI is actually known.
        Font = new Font("Segoe UI", 9.5f);

        BuildLayout();

        _api.SessionEnded += OnSessionEnded;
        _shell.RefreshRequested += async () => { if (!_busy) await LoadAccountsAsync(); };
        _shell.OpenUrlRequested += OpenUrl;
        // Deferred like sign-in: the confirmation is a modal TaskDialog, and opening one inside the
        // WebView2 message callback crashes the host.
        _shell.RemoveAccountRequested += id => BeginInvoke(async () => await RemoveAccountAsync(id));
        _shell.AliasSaveRequested += (id, alias) => BeginInvoke(async () => await SaveAliasAsync(id, alias));
        _shell.AliasClearRequested += id => BeginInvoke(async () => await ClearAliasAsync(id));
        // Backs the page's "Open RSL Companion" button, which posts back openUrl with this value. Not a
        // constant: it names the account being played, so it is re-pushed whenever that changes.
        RefreshSiteUrl();
        // Defer to the message loop: SignInRequested is raised from inside a WebView2 message handler,
        // and opening a modal dialog (a nested message loop) directly inside that callback crashes the
        // WebView2 host. BeginInvoke lets the handler return first, then shows the dialog.
        _shell.SignInRequested += () => BeginInvoke(new Action(SignIn));
        _shell.SignOutRequested += () => BeginInvoke(new Action(SignOut));
        _shell.NoticeDismissRequested += () => _shell.SetNotice(null);
        _shell.InstallUpdateRequested += async () => await InstallUpdateAsync();
        // Persisted: someone who wants the engine trace usually wants it for more than one export
        // (they are reporting a problem), and someone who doesn't should never see it again.
        _shell.SetLogDetail(UserSettings.Current.ActivityLogDetail);
        _shell.SetTheme(UserSettings.Current.EffectiveTheme);
        _shell.LogDetailChanged += detail =>
        {
            if (!IsAdmin) return; // the toggle is admin-only; a stray message from the page changes nothing
            UserSettings.Current.ActivityLogDetail = detail;
            UserSettings.Current.Save();
            _shell.SetLogDetail(detail);
        };
        _shell.CopyLogRequested += CopyLastRunLog;
        _shell.FeedbackSubmitted += async (category, message, includeLog) =>
            await SubmitFeedbackAsync(category, message, includeLog);
#if EXTRACTION
        // Nobody is an admin until a session says so, so the engine's run log stays off disk until then.
        Engine.SetWriteLogFiles(false);
#endif
#if EXTRACTION
        // The export action lives on the shell's live tile; it reads the running game and routes by
        // the in-game id it finds there, regardless of which tile drove the label.
        _shell.ExportRequested += async () => await ExportAccountAsync();
        // Export availability is gated on being signed in — set in EnterSignedInAsync, not here.
        FormClosed += (_, _) => _statusCts.Cancel(); // stop the poll touching a disposed form
#endif
        FormClosed += (_, _) => _refreshCts.Cancel(); // same, for the account refresh
        // Last thing this process does: hand a downloaded-but-unapplied update to the installer, so
        // quitting is a real way to apply one and not just a way to postpone it.
        FormClosed += (_, _) => ApplyStagedUpdateOnExit();
        FormClosed += (_, _) => SingleInstance.SetHandler(null);

        Load += async (_, _) =>
        {
            _shell.Start();
#if EXTRACTION
            ApplyGameState(GameState.NotRunning, force: true); // render a status before the first poll
            _ = PollGameStatusAsync(_statusCts.Token);
#endif
            // Being out of date is not an account fact, so this does not wait for a session. It used
            // to run from EnterSignedInAsync, which meant someone who never signed in — or who
            // signed out, or whose saved session had gone — was never told a new version existed,
            // and the release they were missing might be the one covering their game build.
            StartUpdatePolling();

            // The game-status poll above runs regardless of sign-in. Everything account-related waits
            // until there is a session — the window opens signed-out and the user signs in from the
            // top bar (see SignIn).
            _shell.SetSignedOut();
            // From here on, a launch from the website reaches this window — including any that
            // arrived while it was being built, which SingleInstance held until now.
            SingleInstance.SetHandler(OnForwardedLaunch);
            await RestoreSessionAsync();

            // Asked last, on a painted window with the session already settled: this is a question
            // about the app, and one modal at a time. RestoreSessionAsync may itself have asked about
            // staying signed in, and stacking two dialogs on a first run reads as an interrogation.
            AskAutoUpdateIfUnanswered();
        };
    }

    // Startup window size, in 96-DPI units — i.e. the size the page's own CSS pixels are measured in,
    // which is what decides whether a row of account tiles fits. At this height the accounts pane
    // clears a full tile row (header + tile + its action button) with the update banner showing.
    private const int DesignWidth = 1210;
    private const int DesignHeight = 780;
    private const int DesignMinWidth = 820;
    private const int DesignMinHeight = 560;

    /// <summary>
    /// Sizes and centres the window against the monitor it actually opens on.
    ///
    /// <para><b>Setting <c>Width</c>/<c>Height</c> in the constructor was a HiDPI bug, not a style
    /// choice.</b> A <see cref="Form"/> only rescales assigned bounds when <c>AutoScaleDimensions</c>
    /// is set, which it is not here, so 1210×748 was applied as raw device pixels: on a 200% display
    /// the window opened at 605×374 logical px — half its intended size — and the WebView2 page, which
    /// *is* DPI-aware, got a ~605 px CSS viewport. That is where the scrollbar across the accounts
    /// pane came from; the page was never too big, the window was too small.</para>
    ///
    /// <para>Clamped to the work area because the design height can exceed a short screen, and a
    /// window taller than the desktop reintroduces the same clipping from the other direction.</para>
    /// </summary>
    private void ApplyStartupBounds()
    {
        float scale = DeviceDpi / 96f;
        int Scaled(int v) => (int)Math.Round(v * scale);

        var work = Screen.FromHandle(Handle).WorkingArea;
        MinimumSize = new Size(Math.Min(Scaled(DesignMinWidth), work.Width),
                               Math.Min(Scaled(DesignMinHeight), work.Height));

        int w = Math.Min(Scaled(DesignWidth), work.Width);
        int h = Math.Min(Scaled(DesignHeight), work.Height);
        Bounds = new Rectangle(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h);
    }

    // ── Custom window chrome ─────────────────────────────────────────────────────────────────────────
    //
    // The window has no native title bar: the page's top bar is the caption (app-region: drag) and
    // draws its own minimize / maximize / close. The native *frame* stays — only the caption is cut
    // out of the non-client area in WM_NCCALCSIZE — so the side and bottom resize edges, Aero Snap,
    // Windows 11's rounded corners and shadow all keep working. The top edge has no frame left to
    // resize from, so a thin client strip (TopResizeStrip) above the page answers HTTOP instead,
    // painted in the top bar's own colour. The native caption comes back whenever there is no page to
    // carry the controls: WebView2 failed to start, or the native sign-in panel is covering it.

    private const int WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084;
    private const int HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTCLIENT = 1;
    private const int SM_CXFRAME = 32, SM_CYFRAME = 33, SM_CXPADDEDBORDER = 92;
    private const int DesignTopResizeStrip = 4;

    private bool _customChrome = true;
    private bool _shellUnavailable;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    private int FrameY => GetSystemMetricsForDpi(SM_CYFRAME, (uint)DeviceDpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, (uint)DeviceDpi);
    private int FrameX => GetSystemMetricsForDpi(SM_CXFRAME, (uint)DeviceDpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, (uint)DeviceDpi);

    /// <summary>Switches between the page's caption and the native one, and re-lays the frame out.</summary>
    private void SetCustomChrome(bool on)
    {
        if (_customChrome == on) return;
        _customChrome = on;
        ApplyTopResizeStrip();
        if (IsHandleCreated)
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020); // NOSIZE|NOMOVE|NOZORDER|NOACTIVATE|FRAMECHANGED
    }

    private void ApplyTopResizeStrip()
    {
        int strip = _customChrome && WindowState != FormWindowState.Maximized
            ? (int)Math.Round(DesignTopResizeStrip * DeviceDpi / 96f) : 0;
        if (Padding.Top != strip) Padding = new Padding(0, strip, 0, 0);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ApplyTopResizeStrip();
        _shell.SetMaximized(WindowState == FormWindowState.Maximized);
    }

    protected override void WndProc(ref Message m)
    {
        if (_customChrome && m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
        {
            // Let Windows compute the client rect with the full frame, then hand the caption back to
            // the client. Maximized, the window hangs past the monitor by the frame width on every
            // side, so the top keeps that much inset or the page's top row would sit off-screen.
            int top = System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 4);
            base.WndProc(ref m);
            // IsZoomed, not WindowState: WinForms updates WindowState on WM_SIZE, which comes after
            // this, so mid-restore it still says Maximized and the inset outlived the maximize.
            if (IsZoomed(Handle)) top += FrameY;
            System.Runtime.InteropServices.Marshal.WriteInt32(m.LParam, 4, top);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
        if (_customChrome && m.Msg == WM_NCHITTEST && (int)m.Result == HTCLIENT && !IsZoomed(Handle))
        {
            var p = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
            if (p.Y < Padding.Top)
                m.Result = p.X < FrameX ? HTTOPLEFT : p.X >= ClientSize.Width - FrameX ? HTTOPRIGHT : HTTOP;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Here rather than in the constructor: DeviceDpi and the target monitor are only known once
        // the handle exists.
        ApplyStartupBounds();
    }

    /// <summary>
    /// Re-establishes a session without asking, in the two cases where that is possible: this process
    /// was launched from the website with a handoff code, or a previous run saved one.
    ///
    /// <para>Runs on Load rather than before the window exists. Both paths make a network call, and
    /// the saved-session path may raise a Windows Hello prompt — putting either in front of the first
    /// paint would give the user a hang with nothing on screen to explain it.</para>
    /// </summary>
    private async Task RestoreSessionAsync()
    {
        // Held for the whole restore so a launch forwarded meanwhile (see OnForwardedLaunch) applies
        // after it rather than racing it for the session.
        await _sessionGate.WaitAsync();
        try { await RestoreSessionCoreAsync(); }
        finally { _sessionGate.Release(); }
    }

    private async Task RestoreSessionCoreAsync()
    {
        // The launch code wins: it is fresher than anything on disk, expires in about a minute, and
        // is the reason this process was started at all.
        var launch = Interlocked.Exchange(ref _launch, null);
        if (launch is not null && launch.ResolveTarget(_config) is null)
        {
            // The saved session below is unaffected — it belongs to an environment the user already chose.
            RefuseLaunch(launch);
            launch = null;
        }

        if (launch is not null)
        {
            try
            {
                var session = await _handoff.SignInAsync(launch);
                await AdoptSessionAsync(session);
                await KeepSessionPerChoiceAsync(session);
#if EXTRACTION
                // Only a site button that uploads says so (intent=update, or the card's account id);
                // /connect-extractor launches after a plain sign-in and must stay a sign-in. The game
                // poll has usually not identified the account yet this early, which is why this records
                // a request rather than exporting on the spot.
                if (launch.RequestsUpdate) RequestSiteUpdate(launch.AccountId);
#endif
                return;
            }
            catch (Exception ex)
            {
                // Codes die after ~60s, so a launch that queued behind a slow start legitimately
                // arrives dead. Say so and fall through to the saved session.
                ReportHandoffFailure(ex);
            }
        }

        if (!SessionManager.HasSavedSession) return;

        if (UserSettings.Current.SessionProtection == SessionProtection.WindowsHello)
            Log("Unlocking your saved session with Windows Hello…");

        var restored = await _sessions.TryRestoreAsync();
        if (restored is null)
        {
            // Nothing to act on: TryRestoreAsync has already decided whether the saved session was
            // rejected (and cleared it) or merely unreachable (and kept it for the next launch).
            Log("Couldn't reopen your saved session — please sign in again.");
            return;
        }

        await AdoptSessionAsync(restored);
    }

    /// <summary>
    /// A link naming an API that is not ours. Refused out loud, in a dialog rather than only the log:
    /// any web page can open this scheme, and one that names its own host is asking for the account
    /// export. Nothing was sent.
    /// </summary>
    private void RefuseLaunch(HandoffLaunch launch)
    {
        Log(launch.RefusalMessage);
        TaskDialog.ShowDialog(this, new TaskDialogPage
        {
            Caption = "RSL Companion",
            Heading = "Sign-in link refused",
            Text = launch.RefusalMessage,
            Icon = TaskDialogIcon.ShieldWarningYellowBar,
            Buttons = { TaskDialogButton.OK },
        });
    }

    /// <summary>
    /// A website launch whose code could not be redeemed. Logged and put on the notice banner, since
    /// the user is looking at the site waiting for something to happen and the console may be
    /// collapsed. A <see cref="HandoffException"/> is already phrased for the user and already says
    /// what to do — expired/used (401), refused by the server (403, its own message), throttled
    /// after the one retry (429), down (503) — which "the link may have expired" would misreport.
    /// </summary>
    private void ReportHandoffFailure(Exception ex)
    {
        var message = ex is HandoffException
            ? ex.Message
            : "Couldn't finish signing in from the website — the link may have expired. Launch the Extractor again from rslcompanion.com.";
        Log(message);
        Log("Handoff exchange failed: " + ex.Message, detail: true);
        _shell.SetNotice(message);
        ReportError("handoff", ex);
    }

    /// <summary>
    /// Saves a website-launched session the way the user already decided, or asks if they never have.
    /// Asked after the UI is up, not before: this path had no sign-in screen to put a checkbox on, so
    /// the question arrives once the user can see what it applies to. When it <i>was</i> answered, the
    /// new session replaces the saved one — leaving the old file would reopen the previous session
    /// (possibly another account) on the next launch.
    /// </summary>
    private async Task KeepSessionPerChoiceAsync(AuthSession session)
    {
        if (UserSettings.Current.SessionProtectionChosen)
            await _sessions.PersistAsync(session);
        else
            await AskProtectionIfUnansweredAsync(session);
    }

    /// <summary>
    /// Receives every launch forwarded by a second process (<see cref="SingleInstance"/>), on the pipe
    /// thread. <b>This window is the only receiver</b> — see <see cref="HandleForwardedLaunchAsync"/>.
    /// </summary>
    private void OnForwardedLaunch(string[] args)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => _ = HandleForwardedLaunchAsync(args)); }
        catch { /* handle destroyed between the guard and the marshal — the app is closing */ }
    }

    /// <summary>
    /// A launch from the website while this window is already open — "Update Data" on the site with
    /// the app running is the ordinary case. Until 1.40 only an open sign-in panel listened for
    /// these, so a signed-in window silently dropped the code: no exchange, no window coming forward,
    /// and the site reporting that the app didn't respond.
    ///
    /// <para>Handled exactly like a fresh launch: same allow-list, same exchange, and the session
    /// switches to whatever the link signed in (another account or another server included). The
    /// window comes forward for any launch, <c>ping</c> included — that is the answer to "open the
    /// app" when it is already open.</para>
    ///
    /// <para><b>The code is redeemed immediately, the switch is what waits.</b> It is single-use and
    /// lives about 60 seconds, and the site watches for the redemption to decide whether the app
    /// responded, so it cannot sit behind an export (seconds, most of it the server's import) or a ~40 s calibration. Swapping the session
    /// under a running export can, so that part waits for the window to be idle and says so.</para>
    /// </summary>
    private async Task HandleForwardedLaunchAsync(string[] args)
    {
        BringToForeground();

        var launch = ProtocolHandler.TryGetHandoff(args);
        if (launch is null) return; // ping, or a plain second start: surfacing the window was the answer

        if (_signIn is { } panel)
        {
            panel.AcceptLaunch(launch); // the panel is waiting for exactly this, and owns its checkbox
            return;
        }

        if (launch.ResolveTarget(_config) is null)
        {
            RefuseLaunch(launch);
            return;
        }

        Log("Signing in from rslcompanion.com…");
        AuthSession session;
        try
        {
            session = await _handoff.SignInAsync(launch);
        }
        catch (Exception ex)
        {
            ReportHandoffFailure(ex);
            return;
        }

        await _sessionGate.WaitAsync();
        try
        {
            // An export already in flight when the button was pressed is sending exactly what the
            // button asks for, so it answers the request; a second one straight after would only
            // upload the same snapshot again.
            var exportAlreadyRunning = _busy && _busyKind == "export";
            if (_busy)
            {
                Log("Signed in from the website. Switching to it as soon as the current task finishes…");
                while (_busy && !IsDisposed) await Task.Delay(250);
                if (IsDisposed) return;
            }

            // The user may have opened Sign In while the exchange ran; this launch answers it.
            CloseSignIn();

            if (_api.Session is { } previous && (previous.Uid != session.Uid || previous.Target != session.Target))
            {
                // The tiles and the admin state belong to the account being left.
                _api.SignOut();
                ApplyAdminState();
                _loadedAccounts.Clear();
                _sharing = null;
            }

            _shell.SetNotice(null); // an earlier failed launch's notice is answered now
            await AdoptSessionAsync(session);
            Log($"Signed in from rslcompanion.com as {session.Email ?? session.DisplayName ?? session.Uid}.");
            await KeepSessionPerChoiceAsync(session);
#if EXTRACTION
            if (!launch.RequestsUpdate)
            {
                // A sign-in from the site (/connect-extractor), not an upload button: nothing to send.
            }
            else if (exportAlreadyRunning)
                Log("Your data was just sent to RSL Companion by the update that was already running.");
            else
                RequestSiteUpdate(launch.AccountId);
#endif
        }
        catch (Exception ex)
        {
            Log("Couldn't switch to the website's sign-in: " + ex.Message);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>
    /// Takes over the window's content area with the sign-in view. Invoked from the shell's "Sign In"
    /// button, which is why it is idempotent — a second click while it is already up is a no-op
    /// rather than a second WebView2 on the same page.
    /// </summary>
    private void SignIn()
    {
        if (_signIn is not null) return;

        var panel = new SignInPanel(_config, _handoff, PreferredTarget) { Dock = DockStyle.Fill };
        panel.Completed += async (session, protection) => await OnSignInCompletedAsync(session, protection);
        panel.Cancelled += CloseSignIn;

        _signIn = panel;
        _content.Controls.Add(panel);
        panel.BringToFront();
        // The panel covers the page, and with it the page's caption and window buttons.
        SetCustomChrome(false);
    }

    private async Task OnSignInCompletedAsync(AuthSession session, SessionProtection protection)
    {
        CloseSignIn();

        // Sign-in normally happens inside this window now, but the browser fallback is still there —
        // and when it was used, the browser held the foreground. Pull this window back either way.
        BringToForeground();

        await _sessions.PersistAsync(session, protection);
        await AdoptSessionAsync(session);
    }

    /// <summary>Tears the sign-in view down, revealing the shell underneath it again.</summary>
    private void CloseSignIn()
    {
        if (_signIn is not { } panel) return;
        _signIn = null;
        _content.Controls.Remove(panel);
        panel.Dispose();
        if (!_shellUnavailable) SetCustomChrome(true);
    }

    /// <summary>Hands a freshly obtained session to the API client and lights up the signed-in UI.</summary>
    private async Task AdoptSessionAsync(AuthSession session)
    {
        _api.SignIn(session);
        await EnterSignedInAsync();
    }

    /// <summary>
    /// Asks the stay-signed-in question on the one path that has no sign-in screen to carry it: a
    /// launch straight from the website, where the app is handed a code and is simply signed in.
    ///
    /// <para>Asked <b>once ever</b>, and only when it has never been answered — the default is "don't
    /// save", so staying silent would quietly mean never remembering anyone who signs in from the
    /// site. Answering it here (or on the sign-in panel, or in Actions ▸ Session security) settles it
    /// for good; there is no version of this that nags.</para>
    /// </summary>
    private async Task AskProtectionIfUnansweredAsync(AuthSession session)
    {
        if (UserSettings.Current.SessionProtectionChosen) return;

        var stay = new TaskDialogCommandLinkButton(
            "Keep me signed in",
            "Saved and encrypted for your Windows account, so this app opens ready to use.");
        var dont = new TaskDialogCommandLinkButton(
            "Ask me every time",
            "Nothing is saved. You'll sign in through your browser again next launch.");

        var page = new TaskDialogPage
        {
            Caption = "RSL Companion",
            Heading = $"Stay signed in as {session.Email ?? session.DisplayName ?? session.Uid}?",
            Text = "You can change this at any time from Actions ▸ Session security, which also offers "
                   + "locking the saved session with Windows Hello.",
            Icon = TaskDialogIcon.ShieldBlueBar,
            AllowCancel = false, // there is no third answer; both buttons are a real choice
            Buttons = { stay, dont },
            DefaultButton = stay,
        };

        var chosen = TaskDialog.ShowDialog(this, page) == stay
            ? SessionProtection.WindowsAccount
            : SessionProtection.None;

        await _sessions.PersistAsync(session, chosen);
    }

    /// <summary>
    /// Surfaces this window above whatever currently holds the foreground (typically the browser tab
    /// used for sign-in). Toggling <see cref="Form.TopMost"/> is used deliberately: a plain
    /// <see cref="Form.Activate"/> from a background process is reduced to a taskbar flash by Windows'
    /// foreground lock, whereas the TopMost toggle reliably raises the window without staying pinned.
    ///
    /// <para>A launch forwarded from the website arrives with the foreground already granted to this
    /// process (<see cref="LaunchChannel.TrySend"/> calls <c>AllowSetForegroundWindow</c> first), so
    /// <see cref="Form.Activate"/> works there too; the toggle stays for the paths without a grant.</para>
    /// </summary>
    private void BringToForeground()
    {
        if (!Visible) Show();
        // SW_RESTORE rather than WindowState = Normal: a window minimised from maximised comes back
        // maximised, as it would from the taskbar.
        if (WindowState == FormWindowState.Minimized)
            ShowWindow(Handle, SW_RESTORE);

        bool wasTopMost = TopMost;
        TopMost = true;
        Activate();
        BringToFront();
        TopMost = wasTopMost;
    }

    private const int SW_RESTORE = 9;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    /// <summary>Populates the signed-in UI: identity, export availability, accounts, and update check.</summary>
    private async Task EnterSignedInAsync()
    {
        var session = _api.Session!;
        _shell.SetUser(session.DisplayName, session.Email ?? session.Uid, session.Target);
        ApplyEnvironmentTitle(session.Target);
        RefreshSiteUrl(); // "Open RSL Companion" follows the session to its own site
        if (!session.Target.IsProduction)
            Log($"Signed in to {session.Target.Name} ({session.Target.ApiHost}). Uploads go there, not to rslcompanion.com.");
        _ = RefreshServerPickerAsync(session);
        ApplyAdminState();
        if (_sessionSecurityItem is not null) _sessionSecurityItem.Enabled = true;
        FlushErrorReports();
#if EXTRACTION
        _shell.SetExportAvailable(true);
#endif
        await LoadAccountsAsync();

        // The startup check ran before there was a session, so on the production channel. A session
        // on a dev server moves this install to the channel that includes pre-releases; ask again
        // now rather than up to an hour from now. Same opt-in as the poll itself.
        if (!session.Target.IsProduction && UserSettings.Current.AutoUpdateChecks && !PackagedAppInfo.IsPackaged)
            _ = CheckForUpdateAsync(silent: true);

        // One loop per session, not one per sign-in: signing out and back in must not leave two
        // refreshers running against the same tiles.
        if (!_accountRefreshStarted)
        {
            _accountRefreshStarted = true;
            _ = PollAccountsAsync(_refreshCts.Token);
        }

#if EXTRACTION
        _ = RefreshHeroBaseStatsAsync(_refreshCts.Token);
#endif
    }

    private bool _accountRefreshStarted;

#if EXTRACTION
    /// <summary>Guards the base-stat refresh to once per app session; a re-sign-in must not re-fetch 2.2 MB.</summary>
    private bool _baseStatsChecked;

    /// <summary>
    /// Picks up a newer champion base-stat catalog if RSL Companion is publishing one, so
    /// <c>heroes[].baseStats</c> follows a game rebalance without waiting for a release.
    ///
    /// <para><b>Silent in every direction, deliberately.</b> Offline, 404, malformed, endpoint not
    /// deployed — none of it is worth a line in front of a player, because the bundled catalog is
    /// already correct for the build this release shipped against and the export loses nothing. It
    /// runs after sign-in rather than at export time for the same reason the update check does not
    /// block anything: an export must never wait on a download it can do without.</para>
    /// </summary>
    private async Task RefreshHeroBaseStatsAsync(CancellationToken token)
    {
        if (_baseStatsChecked || !_api.IsAuthenticated) return;
        _baseStatsChecked = true;

        try
        {
            // Both of these parse a 2.2 MB catalog — ~200 ms each, and this method's awaits resume on
            // the UI thread, so left inline they would freeze the window twice on the sign-in path.
            // The parse stays whole rather than skimming for the timestamp because "newer" has to mean
            // newer than a catalog that actually LOADS: a corrupt local file with a future date would
            // otherwise block every update forever while Load quietly used the bundled copy instead.
            var since = await Task.Run(Engine.HeroBaseStatsGeneratedAt, token);

            var response = await _api.GetHeroBaseStatsAsync(since, token);
            if (response.Status != CertificationStatus.Found)
            {
                Log(response.Error ?? "Champion base stats: nothing newer published.", detail: true);
                return;
            }

            var applied = await Task.Run(() => HeroBaseStatsUpdate.Apply(response.Body!), token);
            Log($"Champion base stats: {applied.Outcome} — {applied.Message}", detail: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log("Champion base-stat refresh failed: " + ex.Message, detail: true);
        }
    }
#endif

    // Stops the account refresh when the window closes. Its own source rather than the game poll's:
    // the tiles refresh in every build, including the public one with no extraction engine.
    private readonly CancellationTokenSource _refreshCts = new();

    /// <summary>
    /// How often the tiles are re-read from RSL Companion. Counts, clan and last-sync are server-side
    /// facts that change without this app doing anything — another device syncing, or the same account
    /// updated from the website — so a window left open all day otherwise shows the state at the moment
    /// it was opened. Five minutes is well under the interval at which anyone notices, and it is one
    /// small GET.
    /// </summary>
    private static readonly TimeSpan AccountRefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Re-reads the accounts on a timer, quietly. Skipped while signed out or while something else
    /// holds the app busy — an export ends with its own reload, so refreshing underneath it would only
    /// race that with staler data.
    /// </summary>
    private async Task PollAccountsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(AccountRefreshInterval, token).ConfigureAwait(true); }
            catch (OperationCanceledException) { return; }

            if (token.IsCancellationRequested) return;
            if (!_api.IsAuthenticated || _busy) continue;

            // LoadAccountsAsync(silent) already swallows its own failures; this guard is for anything
            // that could escape it, because one throw here would end the refreshing for the session.
            try { await LoadAccountsAsync(silent: true); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log("Background account refresh failed: " + ex.Message, detail: true); }
        }
    }

#if EXTRACTION
    /// <summary>Reflects the live Raid connection state, and reconciles the live account on connect.</summary>
    /// <summary>
    /// The single status poll: every <see cref="PollInterval"/> it answers both halves of "can we
    /// work with the game right now" — is the process up, and is its account data actually readable
    /// — and reports the combined answer as one status line.
    ///
    /// Polling (rather than reacting to process start/stop) is what makes the two halves stay in
    /// sync. The process appears the moment the launcher starts but the account isn't readable until
    /// the roster has loaded, so a process-change event fires far too early and then never again;
    /// re-checking on a timer means the status catches up on its own, and a game that dies mid-session
    /// is noticed within one interval instead of never.
    ///
    /// Identity only — id and name. Nothing here reads resources, champions or artifacts, and it
    /// never runs the expensive calibration scan; both of those are user-triggered actions.
    /// </summary>
    private async Task PollGameStatusAsync(CancellationToken token)
    {
        var cachePath = Path.Combine(AppContext.BaseDirectory, "offsets_cache.json");

        while (!token.IsCancellationRequested)
        {
            try
            {
                await ProbeGameOnceAsync(cachePath, token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // Never let a probe failure kill the loop — that would freeze the status line on a
                // stale value for the rest of the session.
                ApplyGameState(RaidProcess.IsRunning() ? GameState.Loading : GameState.NotRunning,
                               detail: DescribeExtractionFailure(ex));
            }

            try { await Task.Delay(PollInterval, token).ConfigureAwait(true); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ProbeGameOnceAsync(string cachePath, CancellationToken token)
    {
        if (!RaidProcess.IsRunning())
        {
            ApplyGameState(GameState.NotRunning);
            return;
        }

        // An export or calibration owns the process while it runs; leave the status as-is rather
        // than probing underneath it. The next tick picks up again.
        if (_busy || _calibrating) return;

        var result = await Task.Run(
            () => Engine.DiscoverAccount(cachePath), token);
        if (token.IsCancellationRequested) return;

        switch (result.Status)
        {
            case Engine.AccountDiscoveryStatus.Found when GameUserId(result.AccountId) is int uid:
                _liveUserId = uid;
                _liveName = string.IsNullOrWhiteSpace(result.Name) ? $"Player {uid}" : result.Name;
                ReconcileLiveAccount();
                ApplyGameState(GameState.Connected);
                break;

            case Engine.AccountDiscoveryStatus.Found:
                ApplyGameState(GameState.Loading,
                    detail: "the game reported an account id we don't recognise");
                break;

            case Engine.AccountDiscoveryStatus.SignedOut:
                // Not Connected: the game still holds the account, but frozen at the sign-out, and the
                // engine refuses to export it until the in-game Reconnect.
                ApplyGameState(GameState.SignedOut);
                break;

            case Engine.AccountDiscoveryStatus.NeedsCalibration:
                ApplyGameState(GameState.NeedsCalibration);
                // Published map first: it costs a GET against the ~35s scan below, and it is the same
                // answer. Only when the server has nothing does the user pay to derive it.
                if (await TryCertifyBuildAsync(token)) break;
                // Self-calibrate rather than stranding the user until a release ships their build.
                // Once per build per session: it is a ~35s scan, so it must never land on a timer.
                await TrySelfCalibrateAsync(cachePath, token);
                break;

            default:
                ApplyGameState(GameState.Loading);
                break;
        }
    }

    /// <summary>
    /// Derives a memory map for a game build no shipped catalog covers, so a user who updated Raid
    /// before we published a matching release can still export instead of being stranded.
    ///
    /// Bounded hard: at most one attempt per game build per app session (<see cref="_calibrationAttempted"/>).
    /// A build that genuinely cannot be calibrated — or a game still mid-load — must cost one ~35s
    /// scan, not one every poll. <paramref name="force"/> is how the user retries once the game has
    /// finished loading.
    ///
    /// <para>Also declined while a newer release is known to be waiting — the same reasoning
    /// <see cref="UpdateReportPrompt"/> applies before it starts this flow, enforced here so the
    /// status poll's own <c>NeedsCalibration</c> branch can't route around it. It lives in the method
    /// rather than at the two call sites because it is a property of the scan, not of who asked for
    /// it.</para>
    /// </summary>
    private async Task TrySelfCalibrateAsync(string cachePath, CancellationToken token, bool force = false)
    {
        if (_calibrating || _busy) return;

        // Identify the build so one failure doesn't licence an endless retry loop. Cheap: the hash
        // is memoized in the engine, and this is the same file the probe already stat'd.
        string buildKey = GameBuildKey();

        // Not while a newer release is sitting in the banner: this scan costs the user ~35-50 s, and
        // the release they haven't installed may already ship this build's map — in which case they
        // pay for it and then throw the result away on the next update.
        //
        // Only a KNOWN-newer release declines it. `_isLatestUploader` is null while the check hasn't
        // finished, and stays null when it couldn't run at all — GitHub rate-limits by IP, so that
        // happens on a perfectly good connection — and treating "couldn't ask GitHub" as "don't
        // calibrate" would make reading the local game process depend on a service it has nothing to
        // do with. That is why this is `== false` where UpdateReportPrompt is `== true`: the prompt is
        // deciding whether to START this on its own, and re-runs when the check lands; this is the
        // work itself, reached by a poll that has already found the build uncovered.
        if (!force && _isLatestUploader == false)
        {
            if (_calibrationDeferred.Add(buildKey))
                Log("A newer version of RSL Companion is available, and it may already know this Raid "
                  + "version — installing it from the banner at the top is quicker than the setup this "
                  + "PC would otherwise run. To set it up here anyway, use Actions → Set up this Raid version.");
            return;
        }

        if (!force && !_calibrationAttempted.Add(buildKey)) return;
        if (force) _calibrationAttempted.Add(buildKey);

        _calibrating = true;
        BeginRun("Set up Raid version");
        ApplyGameState(GameState.Calibrating, force: true);
        // Disables the tile buttons for the same reason export does: reading the process while a
        // ~35s scan also has it attached would race the two, and neither result would be trustworthy.
        SetBusy(true);
        Log("This Raid version is new to the app — setting it up now. This takes about a minute, "
          + "happens once per game update, and only works while Raid is fully loaded.");

        try
        {
            // Accumulates under LocalAppData and is read back by KnownOffsets, so this build is
            // never calibrated again — and the same file is shareable: sending it in is what gets
            // the build into the next release so nobody else pays for this scan.
            string exportPath = Engine.LocalCatalogPath;

            var result = await Task.Run(
                () => Engine.Calibrate(cachePath, exportPath), token);

            if (token.IsCancellationRequested) return;

            if (result.Success)
            {
                Log($"All set — found your game account, {result.Name ?? "the game account"}. This Raid version "
                  + "is ready to go on this PC from now on.");
                if (result.ExportedCatalogPath is not null)
                    Log("This also helps RSL Companion support this Raid version for everyone else "
                      + "in the next update.");

                // A dismissible banner, not just an activity-log line: the console starts collapsed,
                // so a silent ~35-50s pause followed by nothing visible would read as the app having
                // done nothing, when it just quietly fixed the one thing that would have blocked export.
                var versionLabel = _buildInfo is { } b ? BuildLabel(b) : "this Raid version";
                // Worded for both ways in: the automatic setup of a new build and Actions → Set up this
                // Raid version, which a player can run on a build that is not new at all.
                _shell.SetNotice($"RSL Companion is set up for Raid {versionLabel}.");
            }
            else
            {
                Log($"Couldn't finish setting up this Raid version: {result.Error}. If Raid was still "
                  + "loading, wait until your heroes are visible, then try again from "
                  + "Actions → Set up this Raid version.");
                NoteCalibrationFailure(buildKey);
                var error = result.Error ?? "unknown";
                ReportError("map", ErrorReports.CodeFor("map", "calibrate", error), "Calibration failed: " + error, null);
            }
        }
        catch (OperationCanceledException)
        {
            // Window closing or game gone — nothing to report.
        }
        catch (Exception ex)
        {
            Log($"Couldn't set up this Raid version: {DescribeExtractionFailure(ex)}");
            NoteCalibrationFailure(buildKey);
            if (IsGameFault(ex)) ReportError("map", ex);
        }
        finally
        {
            _calibrating = false;
            SetBusy(false);
            // Let the next poll re-read reality rather than asserting a state from here.
            _gameState = GameState.NotRunning;
        }
    }

    /// <summary>
    /// Identifies the installed game build for retry bookkeeping. Falls back to a constant when the
    /// game can't be inspected — that only makes the once-per-session guard coarser, never looser.
    /// </summary>
    private static string GameBuildKey()
    {
        try
        {
            using var p = Process.GetProcessesByName("Raid").FirstOrDefault();
            var path = p?.MainModule?.FileName;
            if (path is null) return "unknown";
            var dll = Path.Combine(Path.GetDirectoryName(path)!, "GameAssembly.dll");
            var info = new FileInfo(dll);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc:O}" : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>
    /// Kicks off covering a game build nothing on this PC recognises yet — automatically, not on a
    /// click: the user already knows something is wrong from the status line, so making them also
    /// find and press a button just delays the fix.
    ///
    /// Only when this is the newest uploader — on an older build the release the user hasn't
    /// installed may already carry the map. A build the user has already certified or calibrated is
    /// covered locally even though the shipped catalog still doesn't know it, and must not keep
    /// re-triggering. <see cref="TryCertifyBuildAsync"/> and <see cref="TrySelfCalibrateAsync"/> each
    /// own their once-per-build-per-session guard, so calling both on every state transition is safe.
    /// </summary>
    private void UpdateReportPrompt()
    {
        bool needsCover = _buildInfo is { CoveredByShippedCatalog: false } b
                       && _isLatestUploader == true
                       && !BuildCertification.HasLocalMap(b.GameAssemblyHash);
        if (needsCover) _ = AutoCoverUncoveredBuildAsync();
    }

    /// <summary>
    /// Counts a failed setup of <paramref name="buildKey"/>. The second failure in a session — the automatic
    /// try and a retry, so not "Raid was still loading" — means the game changed in a way this app version
    /// cannot set up by itself: only a new release with a fixed engine can. Said once per build, in the
    /// notice banner as well as the log, and an update check runs at once so the banner offers the release
    /// if there is one (or the log says there is none yet).
    /// </summary>
    private void NoteCalibrationFailure(string buildKey)
    {
        int failures = _calibrationFailures[buildKey] = _calibrationFailures.GetValueOrDefault(buildKey) + 1;
        if (failures != 2) return;
        var label = _buildInfo is { } b ? BuildLabel(b) : "this Raid version";
        var message = $"This version of RSL Companion can't set up Raid {label} by itself; a new version of the app has to be downloaded.";
        _shell.SetNotice(message);
        Log(message);
        _ = CheckForUpdateAsync(silent: false);
    }

    /// <summary>
    /// Published map first: it costs a GET against the ~35s local scan, and it is the same answer.
    /// Only when the server has nothing does the user pay to derive it themselves.
    /// </summary>
    private async Task AutoCoverUncoveredBuildAsync()
    {
        if (await TryCertifyBuildAsync(_statusCts.Token)) return;
        await TrySelfCalibrateAsync(Path.Combine(AppContext.BaseDirectory, "offsets_cache.json"), _statusCts.Token);
    }

#if EXTRACTION
    /// <summary>
    /// Actions ▸ Publish memory map (admins): sends this PC's map for the running build to the
    /// session's server, which then serves it to every player on that build
    /// (<c>docs/build-certification-schema.md</c>). Asks first, since it changes what every one of them
    /// downloads. The server refuses a non-admin, and an entry naming another build.
    /// </summary>
    private async Task PublishBuildMapAsync()
    {
        if (!IsAdmin || _busy) return;
        if (_buildInfo is not { } build)
        {
            Log("Start Raid first: the map published is the one for the Raid version running.");
            return;
        }
        var label = BuildLabel(build);
        if (BuildCertification.ReadMapForPublishing(build.GameAssemblyHash) is not { } map)
        {
            Log($"This PC has no memory map for Raid {label} yet; Actions → Set up this Raid version makes one.");
            return;
        }
        var server = _api.Session?.Target.ApiBaseUrl ?? "the server";
        if (MessageBox.Show(this,
                $"Publish this PC's memory map for Raid {label} to {server}?\n\nEvery player on this Raid version " +
                "will download it instead of setting the version up themselves.",
                "Publish memory map", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        try
        {
            var error = await _api.PublishBuildMapAsync(build.GameAssemblyHash, map, _statusCts.Token);
            Log(error ?? $"Published the memory map for Raid {label}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"Publishing the memory map for Raid {label} failed: {ex.Message}");
        }
    }
#endif

    private static string BuildLabel(Engine.GameBuildInfo b)
        => b.GameVersion is string v && v.Length > 0 ? v : b.GameAssemblyHash[..12];

    /// <summary>
    /// Re-reads which game build is running and whether the release covers it. Called on state
    /// transitions, not per poll: it only changes when the game itself does.
    /// </summary>
    private void RefreshBuildInfo()
    {
        try
        {
            _buildInfo = RaidProcess.IsRunning() ? Engine.TryGetGameBuild() : null;
        }
        catch
        {
            _buildInfo = null;
        }
        UpdateReportPrompt();
    }

    /// <summary>
    /// Asks RSL Companion whether it has published a memory map for the running game build, and
    /// installs it when it has. Returns true only when a map was actually applied, so callers know
    /// whether the expensive local calibration is still needed.
    ///
    /// Bounded to one offer per build per app session unless <paramref name="force"/>d, for the same
    /// reason calibration is: an unanswerable build must not re-prompt on every poll.
    /// </summary>
    private async Task<bool> TryCertifyBuildAsync(CancellationToken token, bool force = false)
    {
        if (_calibrating || _busy) return false;
        if (_buildInfo is not { CoveredByShippedCatalog: false } build) return false;
        if (BuildCertification.HasLocalMap(build.GameAssemblyHash)) return false;

        // The lookup is an authenticated API call like every other; signed out there is nothing to
        // ask, and the user is already being told to sign in.
        if (!_api.IsAuthenticated) return false;

        if (!_certificationOffered.Add(build.GameAssemblyHash) && !force) return false;

        // Consent is per-user, not per-build: once granted it stands, which is the whole point of the
        // checkbox. Asked before anything leaves the machine, because the request carries the build
        // the user is running.
        if (!UserSettings.Current.AutoCheckBuildCertification && !AskToCheckCompatibility(build))
        {
            Log("No problem — setting this Raid version up from your own game instead.");
            return false;
        }

        // Disables the tile buttons for the duration: applying the result re-probes the account, and
        // a "Update user data" click landing mid-check would race that re-probe.
        SetBusy(true);
        var label = BuildLabel(build);
        bool applied = false;
        try
        {
            // The pill, not just a log line: the console starts collapsed, so without this the
            // seconds after "Verify compatibility" show nothing but greyed-out buttons. The poll
            // skips while busy, so this text holds until the finally restores the real state.
            _shell.SetStatus("calibrating", $"New Raid version — checking RSL Companion for Raid {label}…");
            Log($"Checking whether RSL Companion already supports Raid {label}…");

            CertificationResult response;
            try
            {
                response = await _api.GetCertifiedBuildAsync(
                    build.GameAssemblyHash, build.GameVersion, AboutForm.DisplayVersion, token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Log("Couldn't reach RSL Companion just now — setting this Raid version up from your own game instead.");
                Log($"Certification lookup failed: {ex.Message}", detail: true);
                ReportError("map", ex);
                return false;
            }

            if (response.Status == CertificationStatus.NotPublished)
            {
                Log($"RSL Companion doesn't cover Raid {label} yet — setting it up from your own game "
                  + "instead.");
                return false;
            }

            if (response.Status == CertificationStatus.Failed)
            {
                Log($"Couldn't check Raid {label} online — setting it up from your own game instead.");
                if (response.Error is string err) Log($"Certification lookup: {err}", detail: true);
                ReportError("map", ErrorReports.CodeFor("map", "lookup", response.Error ?? ""),
                    "Memory-map lookup failed: " + (response.Error ?? "no detail"), null);
                return false;
            }

            var result = BuildCertification.Apply(response.Body!, build.GameAssemblyHash, AboutForm.DisplayVersion);
            switch (result.Outcome)
            {
                case BuildCertification.Outcome.Applied:
                    Log($"Good news — {result.Message} Reading your game account now.");
                    // Same banner as a local setup gets, for the same reason: the console starts
                    // collapsed, and this quietly fixed the one thing that would have blocked export.
                    _shell.SetNotice($"RSL Companion is set up for Raid {label}.");
                    // Let the next poll re-probe against the result that now exists rather than
                    // asserting a state from here.
                    _gameState = GameState.NotRunning;
                    RefreshBuildInfo();
                    applied = true;
                    return true;

                case BuildCertification.Outcome.NeedsNewerUploader:
                    Log($"Raid {label} is supported, but {result.Message} " +
                        "Use Actions → Check for updates, then try again.");
                    return false;

                default:
                    Log($"Couldn't set this up from RSL Companion — {result.Message}");
                    ReportError("map", ErrorReports.CodeFor("map", "apply", result.Message),
                        "Memory map refused: " + result.Message, null);
                    return false;
            }
        }
        finally
        {
            // Take the "checking online" text back down. Applied: the next poll re-probes and
            // repaints; until then the account is being read. Otherwise the pill goes back to the
            // state the poll last saw (no log line: same state), and a local setup that starts
            // straight after replaces it with its own text.
            if (applied) _shell.SetStatus("loading", "Raid is running — reading your game account…");
            else ApplyGameState(_gameState);
            SetBusy(false);
        }
    }

    /// <summary>
    /// The consent prompt. A native TaskDialog rather than a page banner because it carries the
    /// "don't ask again" checkbox, and because it is asking permission to send the build the user is
    /// running to the server — that is a question, not a notification.
    /// </summary>
    private bool AskToCheckCompatibility(Engine.GameBuildInfo build)
    {
        var check = new TaskDialogButton("Verify compatibility");
        var page = new TaskDialogPage
        {
            Caption = "RSL Companion",
            Heading = $"New Raid version detected ({BuildLabel(build)})",
            Text = "This app hasn't been set up for this Raid version yet. We can run a quick "
                 + "compatibility verification online, which usually takes just a few seconds — "
                 + "otherwise it'll be worked out directly from your game, which takes about a minute.",
            Icon = TaskDialogIcon.Information,
            Buttons = { check, TaskDialogButton.Cancel },
            DefaultButton = check,
            Verification = new TaskDialogVerificationCheckBox("Verify compatibility automatically next time"),
        };

        var clicked = TaskDialog.ShowDialog(this, page);

        // Recorded on consent only: ticking the box and cancelling is a refusal, not a standing yes.
        if (clicked == check && page.Verification!.Checked)
        {
            UserSettings.Current.AutoCheckBuildCertification = true;
            UserSettings.Current.Save();
            Log("Future Raid updates will be checked automatically.");
        }

        return clicked == check;
    }

    /// <summary>
    /// Renders <paramref name="state"/> into the status line, and logs only on a real transition so
    /// a 5-second poll doesn't fill the activity log with the same line over and over.
    /// </summary>
    private void ApplyGameState(GameState state, string? detail = null, bool force = false)
    {
        var previous = _gameState;
        _gameState = state;

        (string kind, string text) = state switch
        {
            GameState.Connected =>
                ("connected", $"Connected — {_liveName} (#{_liveUserId})"),
            GameState.Loading =>
                ("loading", "Raid is running — waiting for game account data…"),
            GameState.Calibrating =>
                ("calibrating", "New Raid version — setting things up (about a minute)…"),
            GameState.NeedsCalibration =>
                ("needsCalibration", "Raid is running — game account can't be identified"),
            GameState.SignedOut =>
                ("signedOut", "Raid is signed out — reconnect in the game to fetch game account details"),
            _ =>
                ("notRunning", "Raid not running — start the game to fetch game account details"),
        };
        _shell.SetStatus(kind, text);

        if (state == previous && !force) return;

        // The build (and whether we cover it) can only have changed across a transition.
        RefreshBuildInfo();

        switch (state)
        {
            case GameState.Connected:
                Log(_loadedAccounts.Any(a => a.UserId == _liveUserId)
                    ? $"Playing as {_liveName} (#{_liveUserId}), a game account in your RSL Companion profile."
                    : $"New game account detected: {_liveName} (#{_liveUserId}), not in your RSL Companion profile yet.");
                TryRunSiteUpdate(); // a site button may be waiting for exactly this
                break;

            case GameState.SignedOut:
                Log("Raid is signed out — your game account was signed in on another device, so what the game "
                  + "shows here is out of date. Press Reconnect in the game before updating your data.");
                break;

            case GameState.NotRunning when previous is GameState.Connected or GameState.Loading or GameState.NeedsCalibration or GameState.SignedOut:
                // Distinguish "never started it" from "it went away underneath us".
                Log("Raid has closed — the game is no longer reachable.");
                _liveUserId = null;
                _liveName = null;
                ReconcileLiveAccount();
                break;

            case GameState.NeedsCalibration:
                // No log line here: TrySelfCalibrateAsync runs straight after and explains itself.
                // Saying "can't identify the account" immediately before "working it out" only reads
                // as a failure the app then contradicts.
                break;

            case GameState.Calibrating:
                break; // TrySelfCalibrateAsync logs the explanation

            case GameState.Loading:
                Log(detail is null
                    ? "Raid is running — waiting for the game account to load."
                    : $"Raid is running, but the game account isn't readable yet: {detail}");
                break;
        }
    }

    // Fast enough that closing the game is noticed promptly, and affordable because a settled probe
    // is a single memory read against a cached address (see ExtractionService.DiscoverAccountAsync).
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Matches the live game account against the imported tiles: an already-imported account gets the
    /// green border, an unknown one is surfaced as a "new game account" tile.
    ///
    /// Called from both sides — when detection finishes and when the tiles reload — because the two
    /// run concurrently at startup. Classifying once inside detection raced the initial account load
    /// and could label an imported account as "new" (or leave a stale "new" tile behind after the
    /// real one arrived).
    /// </summary>
    private void ReconcileLiveAccount()
    {
        if (_liveUserId is not int uid)
        {
            _shell.SetDetectedAccount(null, null);
            _shell.SetIdentified(null);
        }
        else if (_loadedAccounts.Any(a => a.UserId == uid))
        {
            _shell.SetDetectedAccount(null, null);
            _shell.SetIdentified(uid);
        }
        else
        {
            _shell.SetIdentified(null);
            _shell.SetDetectedAccount(uid, _liveName);
        }

        // Which account the site should open on is exactly what this just decided.
        RefreshSiteUrl();
    }
#endif

    /// <summary>
    /// The site URL behind the page's "Open RSL Companion" button.
    ///
    /// When the running game is on an account this profile has already imported, that account is
    /// named in the URL (<c>?account=&lt;in-game id&gt;</c>) so the site opens on the account being
    /// played rather than on whatever that browser last looked at. The site's accounts endpoint
    /// reports this same number as both an account's <c>id</c> and its <c>userId</c>, so the in-game
    /// id needs no translation — it is what its dropdown selects by.
    ///
    /// Nothing is appended when the game is closed, unreadable, or on an account that isn't imported
    /// yet: there would be no entry in the site's dropdown to select, and naming a missing account
    /// would only make the site fall back to its first one anyway.
    /// </summary>
    private string SiteUrl()
    {
        // The session's own site: a dev session's accounts live on dev.rslcompanion.com, and opening
        // prod with a dev account id would select nothing.
        var site = _api.Session?.Target.FrontendUrl ?? _config.FrontendUrl;
#if EXTRACTION
        if (_liveUserId is int uid && _loadedAccounts.Any(a => a.UserId == uid))
            return $"{site}/?account={uid}";
#endif
        return site;
    }

    /// <summary>
    /// Decides whether Actions ▸ Server… is shown, from what the session's own server says.
    ///
    /// <para><b>This is visibility, not permission.</b> Each server enforces its own rule on sign-in
    /// and on every upload (RaidTools' <c>ExtractorAccessService</c>), so a user who got the item
    /// some other way would still be refused by dev. The list lives in RaidTools: the
    /// <see cref="ApiTarget.DevAccessFeature"/> feature, granted per group in Admin ▸ Groups.
    /// Admins see it without being in a group, and a session already on a non-prod server always
    /// does, so nobody gets stuck off prod.</para>
    /// </summary>
    private async Task RefreshServerPickerAsync(AuthSession session)
    {
        if (_serverItem is null) return;
        var show = !session.Target.IsProduction || !PreferredTarget.IsProduction || session.IsAdmin
                   || await _api.IsFeatureOnAsync(ApiTarget.DevAccessFeature);
        // The flag is fetched over the network: if the user signed out or switched meanwhile, that
        // path has already set the item, and this stale answer must not override it. (Compared by
        // identity and server, not reference — a token refresh replaces the session object.)
        if (_api.Session is { } live && live.Uid == session.Uid && live.Target == session.Target)
            _serverItem.Visible = show;
    }

    /// <summary>
    /// Actions ▸ Server…: picks the server the in-app Sign In goes to. Switching signs out of the
    /// current one, because a session belongs to one server for life — the tokens mean nothing on
    /// the other. Picking the server you are already on does nothing.
    /// </summary>
    private async Task ChooseServerAsync()
    {
        var current = _api.Session?.Target ?? PreferredTarget;

        var buttons = ApiTarget.Allowed.Select(t => new TaskDialogRadioButton(
            t.IsProduction ? $"{t.Name} — {t.FrontendUrl}" : $"{t.Name.ToUpperInvariant()} — {t.FrontendUrl}")
            {
                Checked = t.ApiBaseUrl == current.ApiBaseUrl,
                Tag = t,
            }).ToList();

        var page = new TaskDialogPage
        {
            Caption = "RSL Companion",
            Heading = "Which server should this app use?",
            Text = _api.IsAuthenticated
                ? $"You're signed in to {current.ApiHost}. Switching signs you out here and opens the other site to sign in. "
                  + "Dev is a separate database and a separate RSL Companion profile: nothing uploaded to one appears on the other."
                : "Sign In will open the site you pick. Dev is a separate database and a separate RSL Companion profile.",
            Icon = TaskDialogIcon.Information,
            AllowCancel = true,
            Buttons = { TaskDialogButton.OK, TaskDialogButton.Cancel },
        };
        foreach (var b in buttons) page.RadioButtons.Add(b);

        if (TaskDialog.ShowDialog(this, page) != TaskDialogButton.OK) return;
        if (buttons.FirstOrDefault(b => b.Checked)?.Tag is not ApiTarget picked) return;

        // Stored as null for the built-in server, so a later build's different default applies.
        UserSettings.Current.ServerApiBaseUrl = picked == ApiTarget.BuiltIn(_config) ? null : picked.ApiBaseUrl;
        UserSettings.Current.Save();

        if (picked.ApiBaseUrl == current.ApiBaseUrl) return;

        Log($"Server set to {picked.Name} ({picked.ApiHost}).");
        if (_api.IsAuthenticated) await SignOutCoreAsync(everywhere: false);
        SignIn();
    }

    /// <summary>
    /// The title bar names a non-prod environment too, not just the page's badge: it is what shows on
    /// the taskbar and in Alt+Tab, where the page is not visible.
    /// </summary>
    private void ApplyEnvironmentTitle(ApiTarget? target)
    {
        Text = $"Uploader  v{AboutForm.DisplayVersion}"
             + (target is { IsProduction: false } t ? $"  —  {t.Name.ToUpperInvariant()} ({t.ApiHost})" : "");
    }

    private void RefreshSiteUrl() => _shell.SetFrontendUrl(SiteUrl());

    private void BuildLayout()
    {
        // The shell lives inside a content host rather than directly on the form, so that sign-in can
        // take over the same area (see SignIn) by filling _content and coming to the front. Docking
        // it straight onto the form would put it in a z-order argument with the MenuStrip below.
        _shell.Dock = DockStyle.Fill;
        _content.Controls.Add(_shell);
        Controls.Add(_content);

        // Added after the Fill control on purpose: WinForms resolves docking from the highest child
        // index down, so the menu must be last to claim the top strip before the content fills.
        //
        // Hidden: the same items are drawn as the page's own Help menu in its top bar (see
        // PushHelpMenu), so the window has no native chrome above the page. The strip stays as the
        // items' state and their click handlers, and comes back into view only if WebView2 fails
        // to start, which takes the page and its Help menu with it.
        var menu = BuildMenu();
        menu.Visible = false;
        Controls.Add(menu);
        MainMenuStrip = menu;

        _shell.WindowCommand += op => BeginInvoke(() =>
        {
            switch (op)
            {
                case "min": WindowState = FormWindowState.Minimized; break;
                case "max": WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; break;
                case "close": Close(); break;
            }
        });
        _shell.ChromeColorChanged += c => BackColor = c;
        _shell.WebViewUnavailable += () =>
        {
            _shellUnavailable = true;
            SetCustomChrome(false); // no page, so no caption or window buttons: give the native ones back
            menu.Visible = true;
            // The theme colours the page, and there is no page: the native strip has no use for them.
            foreach (ToolStripItem item in _helpMenu!.DropDownItems)
                if (item.Name?.StartsWith("theme-", StringComparison.Ordinal) == true) item.Available = false;
        };
        // Deferred like SignInRequested: several of these open a modal dialog, and opening one
        // inside the WebView2 message callback crashes the WebView2 host.
        _shell.MenuItemInvoked += id => BeginInvoke(() =>
        {
            if (_helpMenu?.DropDownItems[id] is ToolStripMenuItem { Enabled: true, Available: true } item)
                item.PerformClick();
        });
        PushHelpMenu();
    }

    /// <summary>The Help menu's items. Their Enabled/Available/Checked are the one record of its state.</summary>
    private ToolStripMenuItem? _helpMenu;

    /// <summary>
    /// Sends the Help menu to the page as it stands now. Hidden items are left out, and a toggle
    /// carries its tick. Called on every change to an item, so code that flips
    /// <c>_serverItem.Visible</c> or <c>_sessionSecurityItem.Enabled</c> needs to know nothing
    /// about the page.
    /// </summary>
    private void PushHelpMenu()
    {
        if (_helpMenu is null) return;
        var entries = new List<AppShell.MenuEntry>();
        foreach (ToolStripItem item in _helpMenu.DropDownItems)
        {
            if (!item.Available) continue;
            if (item is ToolStripSeparator) { entries.Add(new AppShell.MenuEntry("", "", Separator: true)); continue; }
            // BuildMenu names every item; one without a name could not be clicked back from the page.
            if (item is not ToolStripMenuItem { Name: { Length: > 0 } name } mi) continue;
            // A Tag of string is the item's choice group (Theme): the page draws the group as one row.
            var group = mi.Tag as string;
            entries.Add(new AppShell.MenuEntry(name, mi.Text?.Replace("&", "") ?? "", mi.Enabled,
                mi.CheckOnClick || group is not null ? mi.Checked : null, Group: group));
        }
        _shell.SetHelpMenu(entries);
    }

    private MenuStrip BuildMenu()
    {
        var help = new ToolStripMenuItem("&Actions");
        if (!PackagedAppInfo.IsPackaged)
        {
            help.DropDownItems.Add(new ToolStripMenuItem("Check for &updates…", null,
                async (_, _) => await CheckForUpdateAsync(silent: false)));

            // The way out of the automatic checks, and the way back in. CheckOnClick flips the tick
            // before the handler runs, so the handler reads it rather than negating the setting.
            _autoUpdateItem = new ToolStripMenuItem("Check for updates &automatically", null,
                (_, _) => SetAutoUpdate(_autoUpdateItem!.Checked, announce: true))
            {
                CheckOnClick = true,
                Checked = UserSettings.Current.AutoUpdateChecks,
            };
            help.DropDownItems.Add(_autoUpdateItem);
        }
        // Opt-in, like the update checks: the first failure asks, and this is how to change the answer.
        help.DropDownItems.Add(BuildErrorReportsItem());
#if EXTRACTION
        // The manual retry for a build whose automatic attempt ran too early (game still loading).
        help.DropDownItems.Add(new ToolStripMenuItem("&Set up this Raid version", null,
            async (_, _) =>
            {
                if (!RaidProcess.IsRunning())
                {
                    Log("Start Raid and let it load to the roster first, then try again.");
                    return;
                }
                await TrySelfCalibrateAsync(
                    Path.Combine(AppContext.BaseDirectory, "offsets_cache.json"),
                    _statusCts.Token,
                    force: true);
            }));

        // Admins: hand this PC's map for the running build to RSL Companion, so every player on a build
        // this release predates downloads it instead of scanning. Hidden for everyone else.
        _publishMapItem = new ToolStripMenuItem("&Publish memory map for this Raid version", null,
            async (_, _) => await PublishBuildMapAsync())
        { Visible = false };
        help.DropDownItems.Add(_publishMapItem);
#endif

        // The stay-signed-in choice is made on the sign-in window, which someone with a remembered
        // session may not see for months. This is how they change their mind without the sign-out
        // that would cost them the very thing they were protecting.
        _sessionSecurityItem = new ToolStripMenuItem("Session &security…", null, (_, _) =>
        {
            if (_api.Session is not { } session) return;
            using var dlg = new SessionSecurityForm(_sessions, session);
            dlg.ShowDialog(this);
        })
        { Enabled = false };
        help.DropDownItems.Add(_sessionSecurityItem);

        // Hidden until RefreshServerPickerAsync decides otherwise: only people RaidTools lets use a
        // non-prod server ever see it.
        _serverItem = new ToolStripMenuItem("Se&rver…", null, async (_, _) => await ChooseServerAsync())
        {
            Visible = !PreferredTarget.IsProduction,
        };
        help.DropDownItems.Add(_serverItem);

        // Theme: one choice of four, drawn by the page as a row of chips (the Tag names the group).
        // Applied and saved at once; nothing else in the app depends on it.
        help.DropDownItems.Add(new ToolStripSeparator());
        var themeItems = new List<ToolStripMenuItem>();
        foreach (var (id, label) in UserSettings.Themes)
        {
            var item = new ToolStripMenuItem(label) { Name = "theme-" + id, Tag = "Theme", Checked = UserSettings.Current.EffectiveTheme == id };
            item.Click += (_, _) =>
            {
                foreach (var other in themeItems) other.Checked = other == item;
                UserSettings.Current.Theme = id;
                UserSettings.Current.Save();
                _shell.SetTheme(id);
            };
            themeItems.Add(item);
            help.DropDownItems.Add(item);
        }

        help.DropDownItems.Add(new ToolStripSeparator());
        help.DropDownItems.Add(new ToolStripMenuItem("&About", null, (_, _) =>
        {
            using var about = new AboutForm(_config, _api.Session?.Target);
            about.ShowDialog(this);
        }));

        // Names are the ids the page posts back (see BuildLayout), and the state hooks keep the
        // page's copy of the menu in step with the items.
        var n = 0;
        foreach (ToolStripItem item in help.DropDownItems)
        {
            if (string.IsNullOrEmpty(item.Name)) item.Name = $"help{n}";
            n++;
            item.EnabledChanged += (_, _) => PushHelpMenu();
            item.AvailableChanged += (_, _) => PushHelpMenu();
            if (item is ToolStripMenuItem mi) mi.CheckedChanged += (_, _) => PushHelpMenu();
        }
        _helpMenu = help;

        var menu = new MenuStrip { Dock = DockStyle.Top };
        menu.Items.Add(help);
        return menu;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // No default browser or the shell refused — not worth interrupting the user over.
        }
    }

    /// <summary>
    /// Reloads the tiles from RSL Companion.
    ///
    /// <para><paramref name="silent"/> is what the background refresh uses: it skips the busy flag and
    /// the narration. A periodic reload that greyed the action buttons out and announced itself every
    /// few minutes would be worse than the staleness it exists to fix — the user would see the export
    /// button flicker dead under the cursor for no reason they asked for.</para>
    /// </summary>
    private async Task LoadAccountsAsync(bool silent = false)
    {
        if (!silent)
        {
            SetBusy(true);
            Log("Loading your accounts…");
        }
        try
        {
            var sharingTask = _api.GetSharingSettingsAsync();
            var accounts = await _api.GetAccountsAsync();
            // Null means the server couldn't say; keep what the last load knew rather than blank it.
            _sharing = await sharingTask ?? _sharing;

            // Show only accounts created by this uploader (last synced via the consolidated export).
            _loadedAccounts = accounts
                .Where(a => string.Equals(a.LastSyncMethod, UploaderSyncMethod, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.Name)
                .ToList();

            _shell.SetAccounts(_loadedAccounts
                .Select(a => new AppShell.Tile(a.UserId, a.Name ?? $"Account {a.UserId}", a.ClanName,
                    a.HeroCount, a.ArtifactCount, LastSyncInstant(a.LastSyncDate), a.AccessoryCount,
                    a.Shared ? null : SharingFor(a.UserId), a.Shared, a.IsAliased))
                .ToList());

            if (silent)
            {
                Log($"Background refresh: {_loadedAccounts.Count} account(s).", detail: true);
            }
            else
            {
                Log(_loadedAccounts.Count switch
                {
                    0 => "No game accounts in your RSL Companion profile yet — start Raid, then use the button on your game account "
                       + "to add it.",
                    1 => "Found 1 game account in your RSL Companion profile.",
                    var n => $"Found {n} game accounts in your RSL Companion profile.",
                });
            }
        }
        catch (Exception ex)
        {
            // A silent refresh failing is not news: the tiles simply keep the values they already have,
            // and the next tick tries again. Saying so out loud would turn a flaky minute of Wi-Fi into
            // a recurring error in front of someone who never asked for the reload.
            // An ended session is not a connection problem; OnSessionEnded says what it is.
            if (!silent && ex is not SessionEndedException)
                Log("Couldn't load your accounts — check your internet connection and try again.");
            Log(ex.ToString(), detail: true);
        }
        finally
        {
            if (!silent) SetBusy(false);
#if EXTRACTION
            // The tiles just changed, so the live account's imported/new status may have too.
            ReconcileLiveAccount();
#endif
        }
    }

    /// <summary>
    /// A tile's Remove / Unlink link, after a native confirmation. Only an id among the loaded tiles
    /// is accepted, so a stray message from the page can't name some other account.
    ///
    /// <para><b>Two different actions, chosen by who owns the account.</b> A tile shared with this
    /// user (<see cref="AccountSummary.Shared"/>) was never imported by them, so "remove" means
    /// unlink: drop their pin, and nothing of the owner's is touched. An owned tile is deleted, scoped
    /// to this uploader's sync method the way the site's dashboard scopes its own delete, effective
    /// at once. Before the split a shared tile went to the owner-only delete, which found nothing
    /// under the caller's uid, answered 404, and was reported as removed while the pin stayed.</para>
    /// </summary>
    private async Task RemoveAccountAsync(int userId)
    {
        if (_busy || !_api.IsAuthenticated) return;
        var account = _loadedAccounts.FirstOrDefault(a => a.UserId == userId);
        if (account is null) return;
        var name = string.IsNullOrWhiteSpace(account.Name) ? $"Account {userId}" : account.Name;
        var shared = account.Shared;

        var confirm = new TaskDialogButton(shared ? "Unlink" : "Delete permanently");
        var page = shared
            ? new TaskDialogPage
            {
                Caption = "Unlink shared game account",
                Heading = $"Unlink {name}?",
                Text = $"{name} belongs to someone else, who shared it with you{ShareOriginPhrase(account.ShareOrigin)}. "
                     + "Unlinking only removes it from your RSL Companion profile's list, here and on RSL Companion.\n\n"
                     + "No data is deleted: the owner keeps the game account, its history, plans and sharing "
                     + "settings, and you can link it again while they keep sharing it.",
                Icon = TaskDialogIcon.Information,
                Buttons = { confirm, TaskDialogButton.Cancel },
                DefaultButton = TaskDialogButton.Cancel,
            }
            : new TaskDialogPage
            {
                Caption = "Delete game account",
                Heading = $"Delete {name} from RSL Companion?",
                Text = "The game account's data is deleted from your RSL Companion profile immediately, with no "
                     + "grace period: champions, gear, resources, progress and every snapshot imported by "
                     + "the uploader. If it has no other import, its saved snapshots, plans and sharing "
                     + "settings go too: everyone you shared it with loses access, and it leaves your "
                     + "clan's member list on RSL Companion.\n\n"
                     + "This can't be undone. Your game account in Raid is not affected; updating from "
                     + "Raid imports it again as a new game account, without its history.",
                Icon = TaskDialogIcon.Warning,
                Buttons = { confirm, TaskDialogButton.Cancel },
                DefaultButton = TaskDialogButton.Cancel,
            };
        if (TaskDialog.ShowDialog(this, page) != confirm) return;
        // The dialog is modal but the poll and a site launch keep running: re-check before acting.
        if (_busy || !_api.IsAuthenticated) return;

        SetBusy(true, "remove");
        UploadResult result;
        try
        {
            Log(shared ? $"Unlinking {name}…" : $"Deleting {name} from RSL Companion…");
            result = shared
                ? await _api.UnlinkSharedAccountAsync(userId)
                : await _api.DeleteAccountAsync(userId, UploaderSyncMethod);
        }
        finally
        {
            SetBusy(false);
        }

        Log(result.Success
            ? (shared ? $"Unlinked {name}. Its owner's data is unchanged." : $"Deleted {name} from RSL Companion.")
            : result.Message);
        if (result.Detail is not null) Log(result.Detail, detail: true);
        if (result.Success) await LoadAccountsAsync();
    }

    private async Task SaveAliasAsync(int userId, string rawAlias)
    {
        if (!_api.IsAuthenticated)
        {
            _shell.SetAliasResult(false, "Sign in before changing an account alias.");
            return;
        }
        if (_busy)
        {
            _shell.SetAliasResult(false, "Another action is still running.");
            return;
        }
        var account = _loadedAccounts.FirstOrDefault(a => a.UserId == userId);
        if (account is null || account.Shared)
        {
            _shell.SetAliasResult(false, "Only your own accounts can have an alias.");
            return;
        }

        var alias = (rawAlias ?? string.Empty).Trim();
        if (alias.Length == 0)
        {
            _shell.SetAliasResult(false, "Enter the name to show for this account.");
            return;
        }
        if (alias.Length > 32)
        {
            _shell.SetAliasResult(false, "Keep the alias to 32 characters or fewer.");
            return;
        }

        SetBusy(true, "alias");
        UploadResult result;
        try
        {
            Log($"Updating alias for account #{userId}…");
            result = await _api.SetAccountAliasAsync(userId, alias);
        }
        finally
        {
            SetBusy(false);
        }

        Log(result.Message);
        if (result.Detail is not null) Log(result.Detail, detail: true);
        _shell.SetAliasResult(result.Success, result.Message);
        if (result.Success) await LoadAccountsAsync();
    }

    private async Task ClearAliasAsync(int userId)
    {
        if (!_api.IsAuthenticated)
        {
            _shell.SetAliasResult(false, "Sign in before changing an account alias.");
            return;
        }
        if (_busy)
        {
            _shell.SetAliasResult(false, "Another action is still running.");
            return;
        }
        var account = _loadedAccounts.FirstOrDefault(a => a.UserId == userId);
        if (account is null || account.Shared)
        {
            _shell.SetAliasResult(false, "Only your own accounts can have an alias.");
            return;
        }

        SetBusy(true, "alias");
        UploadResult result;
        try
        {
            Log($"Turning off alias for account #{userId}…");
            result = await _api.ClearAccountAliasAsync(userId);
        }
        finally
        {
            SetBusy(false);
        }

        Log(result.Message);
        if (result.Detail is not null) Log(result.Detail, detail: true);
        _shell.SetAliasResult(result.Success, result.Message);
        if (result.Success) await LoadAccountsAsync();
    }

    /// <summary>
    /// Asks whether to move a game account another RSL Companion profile holds into this one. True to
    /// move, false to just update the copy where it is, null to upload nothing. "Just update" is the
    /// default, so an Enter pressed without reading never takes an account away from anyone.
    /// </summary>
    private bool? AskMoveAccount(string gameName)
    {
        var moveIt = new TaskDialogCommandLinkButton(
            "Move it to my profile",
            "The other profile can take it back within 7 days, but only by updating it with this app while signed in to this game account. After that it's yours alone, with its plans and saved snapshots.");
        var update = new TaskDialogCommandLinkButton(
            "Just update it",
            "It stays in the other profile, which gets this update. Nothing else changes.");
        var page = new TaskDialogPage
        {
            Caption = "Game account in another RSL Companion profile",
            Heading = $"{gameName} is in another RSL Companion profile",
            Text = "Someone else added this game account to RSL Companion. You can move it into your profile, or just update the copy that's there.",
            Icon = TaskDialogIcon.Information,
            Buttons = { moveIt, update, TaskDialogButton.Cancel },
            DefaultButton = update,
            Footnote = new TaskDialogFootnote(PasswordAdvice) { Icon = TaskDialogIcon.Shield },
        };
        var chosen = TaskDialog.ShowDialog(this, page);
        return chosen == moveIt ? true : chosen == update ? false : null;
    }

    /// <summary>
    /// Asks whether to take back a game account that was moved out of this profile into another one.
    /// True to take it back (the upload carries <c>move=true</c>), false to upload nothing.
    ///
    /// <para><b>This upload is the only way back</b> (RaidTools, 2026-12-02): the site's Reclaim
    /// button let a profile that can no longer sign in to the game take the account from the person
    /// who plays it, so a reclaim now needs this app's fresh read of the running game. Cancel is the
    /// default, as "Just update it" is for a move: taking it back deletes the other profile's copy, so
    /// an Enter pressed without reading must not do it. Nothing bars that profile afterwards: whoever
    /// can sign in to the game account can move it again, which is what the password footnote is for.</para>
    /// </summary>
    private bool AskReclaimAccount(string gameName, DateTimeOffset? until)
    {
        var takeBack = new TaskDialogCommandLinkButton(
            "Take it back",
            "It returns to your profile, updated with what this app just read. The other profile's copy is deleted.");
        var page = new TaskDialogPage
        {
            Caption = "Game account moved to another RSL Companion profile",
            Heading = $"{gameName} was moved to another RSL Companion profile",
            Text = until is DateTimeOffset u
                ? $"You can take it back until {u.ToLocalTime():d MMM yyyy, HH:mm}, because this app is reading it from your game right now."
                : "You can take it back for 7 days after the move, because this app is reading it from your game right now.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { takeBack, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
            Footnote = new TaskDialogFootnote(
                "If you didn't expect this move, someone else can sign in to this game account. "
              + "Change the password you sign in to Raid with, so they can't move it again.")
            { Icon = TaskDialogIcon.Shield },
        };
        return TaskDialog.ShowDialog(this, page) == takeBack;
    }

    /// <summary>The move dialog's footnote: whoever can sign in to the game can move the account.</summary>
    private const string PasswordAdvice =
        "Anyone who can sign in to this game account can move it to their own profile with this app. "
      + "If anyone else knows the password you sign in to Raid with, change it.";

    /// <summary>" through your clan" etc., for the unlink dialog; empty when the origin is unknown.</summary>
    private static string ShareOriginPhrase(string? origin) => origin?.ToLowerInvariant() switch
    {
        "clan" => " through your clan",
        "public" => " publicly",
        "link" => " with a share link",
        _ => "",
    };

    /// <summary>
    /// The instant an account was last synced, as ISO-8601 for the page — <b>not</b> a "14 min ago"
    /// label. The page owns that wording and re-derives it on a ticker, because a relative label is
    /// only true at the moment it is written and the tiles outlive that moment by hours.
    /// </summary>
    private static string? LastSyncInstant(DateTimeOffset? when) => when?.ToString("o");

    /// <summary>Sharing settings from the last load that got an answer. Cleared on sign-out.</summary>
    private Dictionary<int, AccountSharing>? _sharing;

    /// <summary>
    /// The tile's Shared / Not shared switch. Null only when the server couldn't say, so the tile
    /// shows nothing rather than a "Not shared" that might be wrong. The link token itself never
    /// reaches the page — only that a link exists.
    ///
    /// <para><c>Url</c> is where clicking the switch goes, in either state: the session's own site, on
    /// that account's dashboard (<c>?account=</c>, the same param "Open RSL Companion" sends), with
    /// <c>sharing=</c> asking the site to open that account's sharing panel. A site that doesn't read
    /// <c>sharing</c> still lands on the account, one click from its Shared button.</para>
    /// </summary>
    private AppShell.Sharing? SharingFor(int userId)
    {
        if (_sharing is null) return null;
        var url = $"{_api.Session?.Target.FrontendUrl ?? _config.FrontendUrl}/dashboard?account={userId}&sharing={userId}";
        return _sharing.GetValueOrDefault(userId) is { IsShared: true } s
            ? new AppShell.Sharing(true, s.PublicLookup, s.ClanLookup ? s.ClanName ?? "" : null,
                !string.IsNullOrEmpty(s.LinkToken), s.AllowEditing, s.ViewerCount, url)
            : new AppShell.Sharing(false, false, null, false, false, 0, url);
    }

    /// <summary>
    /// The release behind the update banner, so clicking it knows what to fetch. Null when the app is
    /// current (or the check never succeeded).
    /// </summary>
    private UpdateInfo? _pendingUpdate;

    /// <summary>Guards against a second download starting on top of the first.</summary>
    private bool _updating;

    /// <summary>
    /// A verified installer sitting on disk, waiting to be applied. Non-null means the download is
    /// done and the only thing left is a restart — either the user clicking the banner again, or
    /// simply quitting, which applies it on the way out.
    /// </summary>
    private string? _stagedInstaller;

    /// <summary>Set once the installer is running, so the exit hook never starts a second copy.</summary>
    private bool _installerLaunched;

    /// <summary>How often the app re-checks for a release while it is open, once enabled.</summary>
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// How long to wait before retrying a check that couldn't reach GitHub at all, and how many such
    /// retries to make before dropping back to the hourly cadence.
    ///
    /// <para>A failed check is a missing answer, not an answer — and the one that fails is usually the
    /// first, seconds after launch, with the network not up yet. Waiting the full hour for the next
    /// one is how a session that started offline never learns a release exists.</para>
    /// </summary>
    private static readonly TimeSpan UpdateRetryInterval = TimeSpan.FromMinutes(5);
    private const int UpdateRetryAttempts = 3;

    /// <summary>Stops the update poll when it is switched off. Null whenever the poll isn't running.</summary>
    private CancellationTokenSource? _updatePollCts;

    /// <summary>Actions ▸ Check for updates automatically. Checked state mirrors the saved preference.</summary>
    private ToolStripMenuItem? _autoUpdateItem;

    /// <summary>
    /// Starts the automatic check — once now, then hourly — if the user has turned it on. Safe to
    /// call repeatedly: a second call while one is already running is a no-op, so enabling from the
    /// menu can share this with startup.
    /// </summary>
    private void StartUpdatePolling()
    {
        // Packaged (MSIX/Store) builds are updated by the Store, so polling GitHub could only ever
        // offer them an install they must not perform.
        if (PackagedAppInfo.IsPackaged) return;
        if (!UserSettings.Current.AutoUpdateChecks) return;
        if (_updatePollCts is not null) return;

        _updatePollCts = CancellationTokenSource.CreateLinkedTokenSource(_refreshCts.Token);
        _ = PollUpdatesAsync(_updatePollCts.Token);
    }

    private void StopUpdatePolling()
    {
        _updatePollCts?.Cancel();
        _updatePollCts?.Dispose();
        _updatePollCts = null;
    }

    /// <summary>
    /// Checks now, then every hour for as long as the window is open.
    ///
    /// <para>An app left running for days was the gap this closes: the check used to happen once, at
    /// sign-in, so a session that stayed open never learned about a release — including the one that
    /// covers a Raid build the user is about to be blocked by.</para>
    /// </summary>
    private async Task PollUpdatesAsync(CancellationToken token)
    {
        try
        {
            bool first = true;
            int retries = 0;
            while (!token.IsCancellationRequested)
            {
                // The FIRST check of a session says what it found even when that is "nothing to do".
                // It is the one people go looking for at startup, and a check that says nothing is
                // indistinguishable from a check that never ran — which is exactly how "it never told
                // me about a new version" gets reported by someone who was already on it. The hourly
                // ones after it stay silent: a repeating "you're up to date" would be noise in a
                // console the user reads for exports.
                var status = await CheckForUpdateAsync(silent: !first);
                first = false;

                // Retry a failed check in minutes rather than in an hour, a few times, then settle
                // back to the normal cadence — a machine that is simply offline must not poll forever
                // on the short timer.
                bool retry = status == UpdateCheckStatus.Failed && retries < UpdateRetryAttempts;
                retries = status == UpdateCheckStatus.Failed ? retries + 1 : 0;
                await Task.Delay(retry ? UpdateRetryInterval : UpdateCheckInterval, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Switched off, or the window closed.
        }
    }

    /// <summary>
    /// Asks, once ever, whether the app may look for new versions on its own.
    ///
    /// <para>Off is the default and staying silent is not an answer, so this is what turns the
    /// default into a decision — the same shape as the stay-signed-in question. Both answers are
    /// real: declining leaves Actions ▸ Check for updates working, so it costs discovery, not the
    /// ability to update. Either way it is settled for good and never asked again; the menu item is
    /// how anyone changes their mind.</para>
    /// </summary>
    private void AskAutoUpdateIfUnanswered()
    {
        if (PackagedAppInfo.IsPackaged) return;
        if (UserSettings.Current.AutoUpdateChecksChosen) return;

        var auto = new TaskDialogCommandLinkButton(
            "Check automatically",
            "Looks for a new version once an hour and shows a banner when one is ready. Nothing "
            + "downloads or installs until you click it.");
        var manual = new TaskDialogCommandLinkButton(
            "Only when I ask",
            "No background checks. Use Actions ▸ Check for updates whenever you want one.");

        var page = new TaskDialogPage
        {
            Caption = "RSL Companion",
            Heading = "Check for updates automatically?",
            Text = "You can change this at any time from Actions ▸ Check for updates automatically.",
            Icon = TaskDialogIcon.Information,
            AllowCancel = false, // there is no third answer; both buttons are a real choice
            Buttons = { auto, manual },
            DefaultButton = auto,
        };

        SetAutoUpdate(TaskDialog.ShowDialog(this, page) == auto, announce: false);
    }

    /// <summary>
    /// Records the automatic-check preference and starts or stops the poll to match. Writing
    /// <c>Chosen</c> here means using the menu counts as answering, so nobody is asked a question
    /// they have already acted on.
    /// </summary>
    private void SetAutoUpdate(bool enabled, bool announce)
    {
        UserSettings.Current.AutoUpdateChecks = enabled;
        UserSettings.Current.AutoUpdateChecksChosen = true;
        UserSettings.Current.Save();

        if (_autoUpdateItem is not null) _autoUpdateItem.Checked = enabled;

        if (enabled)
        {
            if (announce) Log("Automatic update checks are on — once an hour.");
            StartUpdatePolling();
        }
        else
        {
            if (announce) Log("Automatic update checks are off. Use Actions ▸ Check for updates when you want one.");
            StopUpdatePolling();
        }
    }

    /// <summary>
    /// Whether update checks include pre-releases (<c>v1.2.0-dev.1</c>). Production users never do:
    /// the dev channel is for someone working against a dev server — this session's, or the one
    /// picked in Actions ▸ Server while signed out — or already running a pre-release build, which must
    /// go on being offered the next dev build and then the production release it led up to.
    /// </summary>
    private bool UpdateChannelIncludesPrereleases =>
        !(_api.Session?.Target ?? PreferredTarget).IsProduction || ReleaseVersion.Current.IsPrerelease;

    /// <summary>
    /// On a background check (<paramref name="silent"/> = true) failures and "already up to date" are
    /// not reported at the user level — only a real update lights up the banner. A manual check always
    /// logs the outcome. Either way the outcome goes out at the detail level, so "did it even check?"
    /// is answerable after the fact rather than only while someone is watching.
    ///
    /// <para>Returns the outcome so the caller can tell "nothing to do" from "couldn't ask", which
    /// are the same silence on screen and very different things to do next.</para>
    /// </summary>
    private async Task<UpdateCheckStatus> CheckForUpdateAsync(bool silent)
    {
        var status = UpdateCheckStatus.Failed;
        try
        {
            var result = await UpdateChecker.CheckForUpdateAsync(UpdateChannelIncludesPrereleases);
            status = result.Status;
            switch (result.Status)
            {
                case UpdateCheckStatus.UpdateAvailable:
                    // Once per release, not once per hourly check: the banner is what keeps saying it.
                    bool announced = _pendingUpdate?.Version == result.Info!.Version;
                    _pendingUpdate = result.Info;
                    _shell.SetUpdate(result.Info!.Version.ToString());
#if EXTRACTION
                    // Only the extraction build has anything to gate on this: it is what stops an
                    // out-of-date uploader burning 35 s calibrating a build the next release covers.
                    _isLatestUploader = false;
#endif
                    if (!silent || !announced) Log($"Update available: {result.Info.Version}.");
                    break;
                case UpdateCheckStatus.UpToDate:
                    _pendingUpdate = null;
                    _shell.SetUpdate(null);
#if EXTRACTION
                    _isLatestUploader = true;
#endif
                    Log($"You're on the latest version ({AboutForm.DisplayVersion}).", detail: silent);
                    break;
                case UpdateCheckStatus.Failed:
                    // Detail level when silent, but never nothing: a check that left no trace at all
                    // is one nobody can rule out afterwards.
                    Log("Could not check for updates — no internet connection or GitHub is unreachable.",
                        detail: silent);
                    break;
            }
        }
        finally
        {
#if EXTRACTION
            // The prompt is gated on being the latest uploader, which is only known once this
            // finishes — it runs asynchronously well after the first status poll.
            UpdateReportPrompt();
#endif
        }
        return status;
    }

    /// <summary>
    /// Installs the release behind the update banner: download it, verify it, run it, and get out of
    /// its way.
    ///
    /// <para>The banner used to open the GitHub release page, which handed the user a list of assets
    /// (versioned installer, unversioned copy, two checksums, an MSIX, a certificate) and asked them
    /// to pick, download and run the right one. Clicking "a new version is available" means "give me
    /// the new version", so this does all of it.</para>
    ///
    /// <para><b>Neither dead end opens a browser on the user; both report into the banner and offer a
    /// link.</b> A packaged (MSIX/Store) build must never replace itself with an Inno install — the
    /// Store owns those files — and a release with no installer asset has nothing to run. A download
    /// that fails says so where it was promised, stays clickable as its own retry, and puts the manual
    /// download beside it. Launching a browser instead was worse on both counts: it threw away the
    /// retry, and it answered "the update failed" by silently opening a tab, so the user was left
    /// looking at a page nobody told them why they were on — which read as the banner simply being a
    /// link to GitHub.</para>
    ///
    /// <para><b>Downloading never closes the app.</b> The installer is staged and the banner switches
    /// to saying so; nothing is replaced until the user restarts, because they may well be mid-export
    /// or mid-session when they click. From there either route applies it: clicking the banner again
    /// restarts into the new version, or simply quitting applies it on the way out
    /// (<see cref="ApplyStagedUpdateOnExit"/>) so the next launch is already updated.</para>
    /// </summary>
    private async Task InstallUpdateAsync()
    {
        // Second click, download already done: this is the "restart now" the banner is offering.
        if (_stagedInstaller is { } staged)
        {
            RestartIntoUpdate(staged);
            return;
        }

        if (_updating || _pendingUpdate is not { } info) return;

        if (PackagedAppInfo.IsPackaged || info.InstallerUrl is null)
        {
            // get.rslcompanion.com, never the GitHub release page. The release page hands someone six
            // assets and asks them to pick — including a self-signed .msix that cannot install on a
            // machine which has not already trusted the certificate — and it is a developer surface
            // shown to a player who only wanted the new version. The download URL is one file.
            _shell.SetUpdateStatus($"Version {info.Version} has to be installed by hand from here:",
                                   clickable: false,
                                   linkUrl: UpdateChecker.DownloadPageUrl, linkText: "download it yourself");
            Log($"Version {info.Version} can't be installed from here — get it from {UpdateChecker.DownloadPageUrl}.");
            return;
        }

        _updating = true;
        try
        {
            _shell.SetUpdateStatus($"Downloading version {info.Version}…");
            Log($"Downloading version {info.Version}…");

            // Constructed on the UI thread, so its callback marshals back there for us.
            var progress = new Progress<int>(p => _shell.SetUpdateStatus($"Downloading version {info.Version}… {p}%"));
            var installer = await UpdateInstaller.DownloadAsync(info, progress, _refreshCts.Token);

            _stagedInstaller = installer;
            _shell.SetUpdateStatus(
                $"Version {info.Version} is downloaded — restart to install it. Click here to restart now.",
                clickable: true);
            Log($"Version {info.Version} is downloaded. It installs when you restart the app — click "
              + "the banner to restart now, or just close the app when you're done and it applies itself.");
        }
        catch (OperationCanceledException) when (_refreshCts.IsCancellationRequested)
        {
            // The window is closing (the token is the form's). Nothing to report and nowhere to
            // report it. The guard matters: HttpClient signals *its own* 15-minute timeout with the
            // same exception type, and a stalled download swallowed here would leave the banner
            // frozen at a percentage and _updating stuck true, so no later click could retry it.
        }
        catch (Exception ex)
        {
            // The banner stays clickable, so it is still the retry — worth having, because the
            // failures seen here are transient (a dropped connection, antivirus holding the finished
            // file). The link beside it is for when retrying keeps failing.
            _updating = false;
            _shell.SetUpdateStatus($"Couldn't download version {info.Version} — click to try again, or",
                                   clickable: true,
                                   linkUrl: UpdateChecker.DownloadPageUrl, linkText: "download it yourself");
            Log($"Couldn't download version {info.Version}: {DescribeDownloadFailure(ex)} You can click the banner to try "
              + $"again, or install it yourself from {UpdateChecker.DownloadPageUrl}.");
            Log(ex.ToString(), detail: true);
        }
    }

    /// <summary>
    /// Applies a staged update now, at the user's request: start the installer asking it to bring the
    /// app back, and close so it can replace these files.
    ///
    /// <para>Refuses while something is running. Restarting mid-export would abandon it — nothing
    /// corrupts, since an interrupted upload is one failed POST, but losing a read at 90% is a
    /// surprise nobody asked for, and the update is already downloaded and in no hurry.</para>
    /// </summary>
    private void RestartIntoUpdate(string installer)
    {
        if (_installerLaunched) return;

        if (_busy)
        {
            Log("Finishing what's running first — click the banner again in a moment to restart.");
            return;
        }

        try
        {
            _installerLaunched = true;
            _shell.SetUpdateStatus("Restarting to install the update…");
            UpdateInstaller.Launch(installer, relaunch: true);
            Close();
        }
        catch (Exception ex)
        {
            _installerLaunched = false;
            _shell.SetUpdateStatus("Update downloaded — restart to install it. Click here to restart now.",
                                   clickable: true);
            Log("Couldn't start the installer. Close the app and open it again, or install it by hand.");
            Log(ex.ToString(), detail: true);
        }
    }

    /// <summary>
    /// Runs a staged installer as the app exits, so "restart to install" is true however the user
    /// restarts — closing the window counts, not just the banner's restart button. Without this the
    /// app would tell them a restart applies the update and then not apply it.
    ///
    /// <para>Deliberately does <b>not</b> pass <c>relaunch</c>: they closed the app. Applying the
    /// update is finishing what they already agreed to; reopening the window is not.</para>
    /// </summary>
    private void ApplyStagedUpdateOnExit()
    {
        if (_installerLaunched || _stagedInstaller is not { } installer) return;

        try
        {
            _installerLaunched = true;
            UpdateInstaller.Launch(installer, relaunch: false);
        }
        catch
        {
            // Nothing left to tell: the window is gone. The staged file survives and the banner
            // offers it again next launch, since the version check will still report an update.
        }
    }

    // Deliberately OUTSIDE the #if EXTRACTION region below, beside the update code that calls it.
    // It lived inside for a while and broke the engine-less build outright: the update banner is
    // engine-independent by design — a public clone must still be able to update itself — but its
    // failure path called a helper that compiled out with the engine. Nothing here touches the
    // engine; it maps exception types to a sentence. Keep it on this side of the guard.
    /// <summary>
    /// Turns a failed installer download into a sentence naming the likely cause. The user-level log
    /// line is all most people will read, and "IOException: The process cannot access the file" tells
    /// them nothing about what to do; the exception itself still goes out at the detail level.
    ///
    /// <para>Antivirus is called out by name because it is the one seen doing this here: security
    /// software opens or quarantines a freshly written executable, and the write or the rename that
    /// follows fails on a download that was otherwise complete and verified.</para>
    /// </summary>
    private static string DescribeDownloadFailure(Exception ex) => ex switch
    {
        HttpRequestException or TaskCanceledException =>
            "the download was interrupted — check your connection and try again.",
        UnauthorizedAccessException or IOException =>
            "Windows wouldn't let the file be saved. Antivirus scanning the finished installer is the "
          + "usual cause; trying again in a moment normally works.",
        InvalidOperationException => ex.Message + ".",
        _ => ex.Message,
    };

#if EXTRACTION
    /// <summary>
    /// Consecutive uploads RSL Companion refused, reset by the first one it takes. A single rejection
    /// is a moment; a run of them is a symptom, and this is what tells the two apart.
    /// </summary>
    private int _uploadRejections;
    // The notice a failed upload put up, so the next good upload can take it down (and nothing else).
    private string? _uploadNotice;
    // The API's request-rate limiter counts in one-minute windows; a little over one is always past it.
    private static readonly TimeSpan ThrottleRetryDelay = TimeSpan.FromSeconds(65);

    /// <summary>
    /// A website button's request to update that has not run yet.
    ///
    /// <para><b>Why the site's button now uploads.</b> Before 1.41, a launch from "Update Data" (or
    /// "Sync New Account") only signed the app in. The user then had to find the window and press
    /// Update user data, which is the step the button's name promised to do. The link itself
    /// carries no intent. The site sends the same <c>sync?code=…</c> for its dashboard buttons and
    /// for <c>/connect-extractor</c>, the page this app's own Sign In opens. That page's launch
    /// always arrives while <see cref="SignInPanel"/> is waiting, and goes there, so any launch that
    /// does <i>not</i> reach the panel came from a dashboard button. Those are the ones that set it.</para>
    ///
    /// <para>It reads the account open in Raid, the only one this app can read, and the server
    /// files the upload by that account's id. So "Update Data" on a card for a different account
    /// updates the one being played. The log names it.</para>
    /// </summary>
    private readonly SiteUpdateRequest _siteUpdate = new();

    /// <summary>Records a website button's request to update, runs it if possible, and says what it waits on if not.</summary>
    private void RequestSiteUpdate(int? accountId)
    {
        _siteUpdate.Request(DateTime.UtcNow, accountId);
        if (TryRunSiteUpdate()) return;

        Log(_gameState switch
        {
            GameState.NotRunning => "Start Raid and your data will update as soon as your game account is readable.",
            GameState.SignedOut => "Raid is signed out. Press Reconnect in the game, and your data will update after that.",
            GameState.Calibrating or GameState.NeedsCalibration =>
                "Your data will update once this Raid version is set up.",
            _ => "Your data will update as soon as Raid has loaded your game account.",
        });
    }

    /// <summary>
    /// Runs a pending site request if everything it needs is in place. Called when it is made,
    /// when the game's account becomes readable, and whenever a task ends. Returns whether it ran.
    /// </summary>
    private bool TryRunSiteUpdate()
    {
        var resume = _siteUpdate.IsResume; // Evaluate consumes the request
        switch (_siteUpdate.Evaluate(DateTime.UtcNow,
                    signedIn: _api.IsAuthenticated,
                    idle: !_busy && !_calibrating,
                    accountReadable: _gameState == GameState.Connected,
                    out var requestedAccountId))
        {
            case SiteUpdateRequest.Decision.Run:
                // Informed, not blocked: the running game is the only account this app can read.
                var mismatch = _liveUserId is int liveId
                    ? SiteUpdateRequest.MismatchNotice(requestedAccountId,
                        _loadedAccounts.FirstOrDefault(a => a.UserId == requestedAccountId)?.Name,
                        liveId, _liveName ?? $"account #{liveId}")
                    : null;
                if (mismatch is not null)
                {
                    Log(mismatch);
                    _shell.SetNotice(mismatch);
                }
                Log(resume ? "Signed in again, so the update that was interrupted is running now."
                           : "Updating your data, as requested from rslcompanion.com.");
                _ = ExportAccountAsync();
                return true;
            case SiteUpdateRequest.Decision.Expired:
                Log(resume ? "The interrupted update was dropped because nobody signed in within 10 minutes."
                           : "The update requested from rslcompanion.com timed out waiting for Raid. Press Update user data when the game is ready.");
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Extracts the live account from the game, checks it against the accounts already created by
    /// this uploader, and exports it to RSL Companion. The consolidated profile carries the in-game
    /// account id — the "handle" identity, deliberately distinct from the signed-in uploader — and
    /// the server create-or-updates the account keyed by that id: an existing account is refreshed,
    /// an unknown one is created. Afterwards the matching tile is highlighted and selected.
    /// </summary>
    private async Task ExportAccountAsync()
    {
        SetBusy(true, "export");
        BeginRun("Update user data");
        Log("Reading your game account from Raid — keep the game open until this finishes.");
        // Where an update's time goes, one detail line at the end. The engine's own timing summary
        // covers the read in depth; this is the part it cannot see.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var stages = new List<string>();
        // Which part an unexpected exception came from, for an error report: the game read, or the upload.
        var failStage = "read";
        void Stage(string name)
        {
            stages.Add($"{name} {clock.ElapsedMilliseconds:N0} ms");
            clock.Restart();
        }
        try
        {
            var profile = await ExtractProfileAsync();
            Stage("read");

            // A scan can return without throwing even when it read the wrong offsets — a bad
            // extraction looks like an empty or garbage account, not a crash. RSL Companion can't
            // tell "this account really has nothing" from "this reading is wrong", so catch it here
            // rather than shipping it.
            // The name is not part of this check: a brand-new account has none until the player picks
            // one in Raid (the game stores a null there, observed 2026-11-30 on a level-2 account), and
            // that account is real. The engine already refuses the misreads that matter, an empty
            // roster or an all-zero inventory.
            if (GameUserId(profile.AccountId) is not int)
            {
                Log("Something looks wrong with the data read from Raid, so it wasn't sent to RSL "
                  + "Companion. If Raid just updated, try Actions → Set up this Raid version, then "
                  + "Update user data again.");
                ReportError("read", "read.no-account-id", "The read returned no valid account id.", null);
                return;
            }

            var gameId = profile.AccountId;
            var gameName = string.IsNullOrWhiteSpace(profile.AccountName) ? $"Player {gameId}" : profile.AccountName;
            // Counts, in the names the game uses on screen — they are the one thing here a player can
            // check against their own account, which is what makes them worth a plain-level line. The
            // in-game id and the resource tally are bookkeeping, so they go to the detail level.
            Log($"Read game account {gameName}: {profile.Count("champions")} champions" +
                (ExportArtifacts
                    ? $", {profile.Count("artifacts")} pieces of gear and {profile.Count("accessories")} accessories."
                    : ". (Gear isn't included in this version.)"));
            Log($"accountId={gameId} resources={profile.Count("resources")} relics={profile.Count("relics")} "
              + $"gemstones={profile.Count("gemstones")} guardians={profile.Count("factionGuardians")}", detail: true);

            // The server derives an account's numeric UserId from this game accountId (parsed as a
            // uint), so that's how we recognise whether this game account is already registered —
            // keyed by the game handle, never by the signed-in uploader.
            int? gameUserId = GameUserId(gameId);
            // The export just read the game, so this IS the live account — record it even if the
            // detection loop never got a turn, otherwise the next tile reload clears the badge.
            if (gameUserId is int liveId)
            {
                _liveUserId = liveId;
                _liveName = gameName;
            }
            var match = gameUserId is int uid ? _loadedAccounts.FirstOrDefault(a => a.UserId == uid) : null;

            // One record per game account: if another profile holds this one, moving it here is the
            // user's decision, asked now. Nothing moves without a yes; "just update" updates that
            // profile's copy, which harms nobody. Not asked for an account this profile owns.
            // An account moved *out* of this profile in the last 7 days is not in the list either, and
            // uploading it is the only way to take it back, so that is asked here too.
            var move = false;
            var reclaim = false;
            var heldElsewhere = false;
            if (gameUserId is int heldId && (match is null || match.Shared))
            {
                var holder = await _api.GetHolderAsync(heldId);
                heldElsewhere = holder?.HeldElsewhere == true;
                if (holder is { HeldElsewhere: true, CanReclaim: true })
                {
                    if (!AskReclaimAccount(gameName, holder.ReclaimableUntil))
                    {
                        Log("Nothing was uploaded.");
                        return;
                    }
                    move = reclaim = true;
                }
                else if (holder is { HeldElsewhere: true, CanMove: true })
                {
                    if (AskMoveAccount(gameName) is not bool choice)
                    {
                        Log("Nothing was uploaded.");
                        return;
                    }
                    move = choice;
                }
            }

            Log(reclaim ? $"Sending it to RSL Companion and taking “{gameName}” back into your profile…"
                : move ? $"Sending it to RSL Companion and moving “{gameName}” into your profile…"
                : heldElsewhere ? $"Sending it to RSL Companion to update “{gameName}” in the profile that holds it…"
                : match is not null ? $"Sending it to RSL Companion to update “{match.Name ?? gameName}”…"
                : $"Sending it to RSL Companion — this will add “{gameName}” to your profile…");
            // Stamp uploader-side provenance onto every export/update. These are the uploader's own
            // concern (not the shared extraction model), so they are added to the engine's JSON here
            // rather than baked into ConsolidatedProfile. The export just read the live game, so
            // read its build version now (cheap — the GameAssembly hash is memoized).
            var gameVersion = (_buildInfo ?? Engine.TryGetGameBuild())?.GameVersion;
            var json = SerializeWithProvenance(profile.Payload, gameVersion);
            Stage("serialize");
            var uploadSession = _api.Session;
            failStage = "upload";
            var result = await _api.UploadConsolidatedAsync(json, move);
            Stage("upload (gzip + POST + server import)");
            Log(result.Message);
            if (result.Detail is string detail) Log($"Sync response: {detail}", detail: true);

            // The API's rate limiter clears within a minute, and nothing about the update has to be
            // redone: the data already read is still the data to send. So the app waits once and
            // sends the same payload again, rather than leaving the player to watch the clock. Once
            // only — a second throttle means something keeps the account busy, and the notice says so.
            // The wait holds the busy flag, so no second export can start under it, and it ends with
            // the window or if the session changes (a different account's upload is not ours to send).
            if (result.Throttled)
            {
                _shell.SetNotice(_uploadNotice = "RSL Companion is getting too many requests from your "
                    + "RSL Companion profile right now, so this update will be sent again in a minute.");
                Log("RSL Companion is busy with your RSL Companion profile's other requests; sending this update again in a minute…");
                await Task.Delay(ThrottleRetryDelay, _statusCts.Token);
                if (_api.Session is not { } now || uploadSession is null
                    || now.Uid != uploadSession.Uid || now.Target != uploadSession.Target)
                {
                    Log("You signed out or switched accounts while waiting, so the update wasn't sent again.");
                    if (_shell.Notice == _uploadNotice) _shell.SetNotice(null);
                    _uploadNotice = null;
                    return;
                }
                Stage("wait for rate limit");
                result = await _api.UploadConsolidatedAsync(json, move);
                Stage("upload again");
                Log(result.Message);
                if (result.Detail is string retryDetail) Log($"Sync response: {retryDetail}", detail: true);
            }
            // A refused update is the one outcome of the button that the player has to know about, and
            // the activity console is collapsed by default — so it goes in the notice banner too. Only
            // the notice this path put up is cleared by a later success; others are not ours to take.
            if (!result.Success)
            {
                _uploadNotice = result.Message;
                _shell.SetNotice(result.Message);
                // Refusals the server meant (403, 409, the daily cap, the rate limiter) are not faults.
                // Only the status goes: the server's body can name the account.
                if (!result.Forbidden && !result.LimitReached && !result.Throttled)
                {
                    var status = UploadStatus(result.Detail);
                    ReportError("upload", status is int code ? $"upload.http-{code}" : "upload.failed",
                        status is int c ? $"Upload rejected with HTTP {c}." : "Upload failed.", null);
                }
            }
            else if (_uploadNotice is not null)
            {
                if (_shell.Notice == _uploadNotice) _shell.SetNotice(null);
                _uploadNotice = null;
            }

            // "Try again in a few minutes" is the right answer to one rejection and the wrong answer
            // to a run of them: a server that keeps refusing this app's uploads is usually one this
            // app is out of date for. So the second consecutive rejection stops advising patience and
            // goes and looks — the check lights the banner if a release exists, and says so in the log
            // if it doesn't, which also rules the theory out instead of leaving the user to wonder.
            // A 403 or a daily-limit 429 is the server deciding about this account, not a sign of an
            // old uploader.
            _uploadRejections = result.Success ? 0
                : result.Forbidden || result.LimitReached || result.Throttled ? _uploadRejections
                : _uploadRejections + 1;
            if (_uploadRejections >= 2)
            {
                Log($"That's {_uploadRejections} uploads in a row RSL Companion wouldn't take — "
                  + "checking whether a newer version of this app is available…");
                await CheckForUpdateAsync(silent: false);
            }

            // Refresh the tiles (a new account now exists). LoadAccountsAsync reconciles the live
            // account against them, so the exported one comes back highlighted as the in-game tile.
            if (result.Success)
            {
                await LoadAccountsAsync();
                Stage("reload accounts");
            }
        }
        catch (OperationCanceledException) when (_statusCts.IsCancellationRequested)
        {
            // The window closed during the rate-limit wait; there is nobody left to tell.
        }
        catch (SessionEndedException ex)
        {
            // OnSessionEnded signs out, tells the user, and queues this update for the next sign-in.
            Log(ex.ToString(), detail: true);
        }
        catch (Exception ex)
        {
            Log($"Couldn't update your data: {DescribeExtractionFailure(ex)}");
            Log(ex.ToString(), detail: true);
            if (failStage != "read" || IsGameFault(ex)) ReportError(failStage, ex);
        }
        finally
        {
            if (stages.Count > 0)
                Log($"Update timing: {string.Join(", ", stages)}.", detail: true);
            SetBusy(false);
        }
    }

    // Mirrors the RaidTools API (ConsolidatedJsonSyncAdapter): an account's numeric UserId is the
    // in-game accountId parsed as a uint. Lets us match the running game account to a registered tile.
    private static int? GameUserId(string? accountId)
        => uint.TryParse(accountId, out var u) ? unchecked((int)u) : null;

    /// <summary>
    /// Turns raw engine errors into something a user can act on — internals like "Offset discovery
    /// failed" mean nothing to them and read like a crash.
    /// </summary>
    /// <summary>
    /// Whether a read failure is worth an error report: not when the game simply isn't there to read
    /// (closed, or signed out on another device), which is the player's situation, not a fault.
    /// </summary>
    private static bool IsGameFault(Exception ex)
        => !ex.Message.Contains("Raid process not found", StringComparison.OrdinalIgnoreCase)
        && !ex.Message.Contains("Raid is signed out", StringComparison.OrdinalIgnoreCase);

    /// <summary>The HTTP status an <see cref="UploadResult.Detail"/> starts with, or null for a network failure.</summary>
    internal static int? UploadStatus(string? detail)
        => detail is { Length: >= 3 } d && int.TryParse(d.AsSpan(0, 3), out var code) && code is >= 100 and < 600
            && (d.Length == 3 || !char.IsDigit(d[3])) ? code : null;

    private static string DescribeExtractionFailure(Exception ex)
    {
        if (ex.Message.Contains("Raid process not found", StringComparison.OrdinalIgnoreCase))
            return "Raid isn't running — start the game, wait for it to load, then try again.";

        if (ex.Message.Contains("Raid is signed out", StringComparison.OrdinalIgnoreCase))
            return "Raid is signed out — your game account was signed in on another device, so the game's data "
                 + "here is out of date. Press Reconnect in the game, then try again.";

        // The engine can't tell "game hasn't finished loading" apart from "game update moved the
        // data around" — both end in discovery failure — so name both rather than guess.
        if (ex.Message.Contains("Offset discovery failed", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Failed to resolve UserContext", StringComparison.OrdinalIgnoreCase))
        {
            return "Couldn't read the game account from Raid. If Raid is still loading, wait for the "
                 + "roster to appear and try again. If it keeps failing, a recent game update may "
                 + "have changed the data format — file upload still works in the meantime.";
        }

        return ex.Message;
    }

    // The export carries the account's ENTIRE artifact vault with real stats since 2026-08-02 —
    // gear in `artifacts[]`, rings/cloaks/banners in `accessories[]`, equipped and vaulted alike.
    //
    // It used to carry equipped ids with every stat field 0, on the belief that artifact stats had
    // moved to Unity ECS. They never did: the scan that "proved" the CachedArtifacts singleton was
    // gone tested one address per 4 KB page. See extraction/docs/artifact-findings.md.
    //
    // The cost of that vault is why this flag exists. Until 1.50.2 the engine hunted the game's heap
    // for it (2–12 s, and often again mid-session as the cached address went stale); it now walks to
    // it from AppModel in ~10–30 ms, and the vault phase is ~0.5 s of decoding ~6,000 records.
    private const bool ExportArtifacts = true;

    /// <summary>
    /// Stamps the uploader-side <c>uploaderVersion</c> / <c>gameVersion</c> fields onto the top level of
    /// the payload the engine serialized, and writes it out, without touching the shared extraction models.
    /// <paramref name="gameVersion"/> is the live Raid build ("11.67.0"); null when it couldn't be
    /// read. <c>uploaderVersion</c> is this app's own build (the value shown in About).
    ///
    /// Kept because when a payload turns out to be wrong, the first question is always which uploader
    /// against which game build produced it — and the server's own triage log keys off both.
    /// </summary>
    private static string SerializeWithProvenance(System.Text.Json.Nodes.JsonObject payload, string? gameVersion)
    {
        var node = payload;
        node["uploaderVersion"] = AboutForm.DisplayVersion;
        node["gameVersion"] = gameVersion;
        return node.ToJsonString();
    }

    /// <summary>
    /// Takes one line of the engine's console output and decides what, if anything, the user sees.
    ///
    /// <para>Everything goes to the activity log as a <i>diagnostic</i> line — hidden unless the
    /// console's "Details" toggle is on. That output is written for debugging a memory map (klass
    /// addresses, offset chains, per-phase timings) and runs to hundreds of lines per export; shown
    /// to a player it reads as either an error or a crash in progress.</para>
    ///
    /// <para>What the user gets instead is the engine's own phase markers, translated. They are the
    /// one part of that stream that is genuinely about progress, and an update is slow enough
    /// (the read ~1 s, the server's import several more) that silence during it is worse than jargon. The phase names are stable
    /// identifiers in <c>ExtractionService</c>, not prose — an unrecognised one simply produces no
    /// plain line rather than leaking the raw name.</para>
    /// </summary>
    private void LogEngineLine(string raw)
    {
        Log(raw, detail: true);

        const string marker = ">>> PHASE START: ";
        int at = raw.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return;

        var phase = raw[(at + marker.Length)..].Trim();
        if (PhaseProgress.TryGetValue(phase, out var friendly)) Log(friendly);
    }

    /// <summary>
    /// Engine phase name → what that phase is doing, in the user's terms. Deliberately partial: the
    /// bookkeeping phases (loading the offset cache, loading the champion name catalog) finish in
    /// milliseconds and naming them adds noise without adding information.
    /// </summary>
    private static readonly Dictionary<string, string> PhaseProgress = new(StringComparer.OrdinalIgnoreCase)
    {
        ["attach"] = "Connecting to Raid…",
        ["calibrate-offsets"] = "First time on this Raid version — working out where the game keeps its data. This takes about a minute.",
        ["resolve-user"] = "Finding your game account in Raid…",
        ["extract-account"] = "Reading your game account details…",
        ["extract-resources"] = "Reading your resources…",
        ["extract-heroes"] = "Reading your champions…",
        ["extract-faction-guardians"] = "Reading your Faction Guardians…",
        ["read-clan"] = "Reading your clan…",
        ["extract-artifacts"] = "Reading your gear and accessories — the slowest part, please wait…",
        ["extract-relics"] = "Reading your relics and gemstones…",
        ["extract-souls"] = "Reading your Awakening Souls…",
        ["extract-progress"] = "Reading your arena, Doom Tower, Cursed City, Grim Forest and Siege progress…",
    };

    /// <summary>
    /// Runs the private extraction engine against the live Raid process on a background thread,
    /// mirroring its console diagnostics into the activity log. Backs "Update user data"; always
    /// pulls resources + champions, and artifacts when <see cref="ExportArtifacts"/> is enabled.
    ///
    /// <para>The engine hands over each console line while the export runs (<see cref="Engine.ExtractConsolidated"/>).
    /// That is what makes its own phase lines visible while a cold vault lookup runs for several
    /// seconds.</para>
    /// </summary>
    private Task<Engine.Profile> ExtractProfileAsync()
    {
        string cachePath = Path.Combine(AppContext.BaseDirectory, "offsets_cache.json");
        return Task.Run(() => Engine.ExtractConsolidated(cachePath, ExportArtifacts, LogEngineLine));
    }
#endif

    /// <summary>
    /// Signs out, offering the stronger form as an explicit second option.
    ///
    /// <para>The two are genuinely different actions, which is why this asks rather than picking.
    /// A plain sign-out forgets the session on this PC. "Everywhere" additionally asks the server to
    /// revoke the Firebase refresh tokens — but Firebase revokes <b>per user, not per device</b>, so
    /// it signs the browser out too, and clears the embedded browser's stored site session. That is
    /// the right answer on a shared or lost machine and the wrong one on a laptop the user is about
    /// to sign back in on, and only they know which they are looking at.</para>
    /// </summary>
    private async void SignOut()
    {
        var everywhere = AskSignOutScope();
        if (everywhere is null) return; // cancelled
        await SignOutCoreAsync(everywhere.Value);
    }

    /// <summary>
    /// Firebase refused to renew the session for good, typically because the user signed out on the
    /// website (which revokes every session of that user, this one included) and maybe signed in there
    /// as someone else. Without this the window kept showing the old identity and every click failed
    /// with the same error. Now the app drops to signed-out, says why in one sentence, and an update
    /// that the refusal interrupted runs again after the next sign-in, within
    /// <see cref="SiteUpdateRequest.Window"/>. It re-reads the game rather than resending the old
    /// payload, so the new profile's own holder check (move / just update) is asked before anything
    /// is uploaded.
    ///
    /// <para>Raised from inside the failing call, while that call's task still holds the busy flag, so
    /// <see cref="_busyKind"/> still says whether an update was what failed. The sign-out itself is
    /// deferred so that task unwinds first.</para>
    /// </summary>
    private void OnSessionEnded(AuthSession ended)
    {
        var interruptedUpdate = _busy && _busyKind == "export";
        if (!IsHandleCreated) return;
        BeginInvoke(async () =>
        {
            // Already signed out, or already on another session (a website launch switched it).
            if (!ReferenceEquals(_api.Session, ended)) return;

            await SignOutCoreAsync(everywhere: false, sessionEnded: true);
            var message = FirebaseAuthClient.SessionEndedMessage;
#if EXTRACTION
            if (interruptedUpdate)
            {
                _siteUpdate.Request(DateTime.UtcNow, resume: true);
                message = message.TrimEnd('.') + ", and your update will run after you sign in again.";
            }
#endif
            Log(message);
            _shell.SetNotice(message);
        });
    }

    /// <summary>
    /// The sign-out itself, shared by the Sign out menu, a server switch and a session the server
    /// ended. <paramref name="sessionEnded"/> keeps the stay-signed-in choice: the user did not sign
    /// out, so their answer still stands for the next sign-in. Only the dead token is deleted.
    /// </summary>
    private async Task SignOutCoreAsync(bool everywhere, bool sessionEnded = false)
    {
        if (everywhere)
        {
            Log("Signing out everywhere…");
            if (await _api.RevokeSessionAsync())
                Log("Your sessions have been revoked, including the website's.");
            else
                Log("The server could not be reached, so other sessions may still be active. This device is signed out.");
        }

        await SessionManager.ForgetAsync();
        if (!sessionEnded)
        {
            UserSettings.Current.SessionProtection = SessionProtection.None;
            UserSettings.Current.Save();
        }

        _api.SignOut();
        ApplyAdminState();
        _loadedAccounts.Clear();
        _sharing = null;
        if (_sessionSecurityItem is not null) _sessionSecurityItem.Enabled = false;
#if EXTRACTION
        _shell.SetExportAvailable(false);
        _siteUpdate.Clear(); // it was asked for on behalf of the session that just ended
#endif
        // Drop straight to the signed-out UI in place rather than restarting the process; the
        // game-status poll keeps running, and the top bar shows the "Sign In" button again.
        _shell.SetSignedOut();
        ApplyEnvironmentTitle(null);
        // Signed out, the server can't be asked who may pick — so the picker stays only for someone
        // already pointed off prod, who must always have the way back.
        if (_serverItem is not null) _serverItem.Visible = !PreferredTarget.IsProduction;
        // The tiles are gone, so nothing is "imported" any more — stop naming an account on the
        // helper link, which would otherwise select it for whoever signs in next in that browser.
        RefreshSiteUrl();
    }

    /// <summary>
    /// Asks which kind of sign-out this is. Returns true for "everywhere", false for this device
    /// only, or null if the user backed out.
    ///
    /// <para>The "everywhere" button states the browser consequence up front rather than in a
    /// follow-up confirmation: it is the surprising part, and a user who reads it after the fact has
    /// already been signed out of the site.</para>
    /// </summary>
    private bool? AskSignOutScope()
    {
        // Command links rather than plain buttons: the difference between these two is entirely in
        // the consequence, which needs a sentence, not a verb.
        var thisDevice = new TaskDialogCommandLinkButton(
            "Sign out", "Forget this session on this PC.");
        var everywhere = new TaskDialogCommandLinkButton(
            "Sign out everywhere",
            "Also revoke your other sessions. This signs you out of rslcompanion.com in your browser too.");

        var page = new TaskDialogPage
        {
            Caption = "Sign out",
            Heading = "Sign out of RSL Companion?",
            Text = "Your saved session on this PC will be deleted either way.",
            Icon = TaskDialogIcon.ShieldBlueBar,
            AllowCancel = true,
            Buttons = { thisDevice, everywhere, TaskDialogButton.Cancel },
            DefaultButton = thisDevice,
        };

        var clicked = TaskDialog.ShowDialog(this, page);
        if (clicked == everywhere) return true;
        if (clicked == thisDevice) return false;
        return null;
    }

    /// <summary>
    /// Marks the app busy. <paramref name="kind"/> ("export", or null for background work like an
    /// account reload) tells the page which button is the one running, so it can show progress on it
    /// instead of only greying everything out.
    /// </summary>
    private void SetBusy(bool busy, string? kind = null)
    {
        _busy = busy;
        _busyKind = busy ? kind : null;
        UseWaitCursor = busy;
        _shell.SetBusy(busy, kind);
#if EXTRACTION
        // A site-requested update that was waiting for this task to finish can go now. Deferred so
        // the task that is ending finishes unwinding first.
        if (!busy && _siteUpdate.Pending && IsHandleCreated)
            BeginInvoke(TryRunSiteUpdate);
#endif
    }

    /// <summary>What <see cref="SetBusy"/> last said is running ("export", or null).</summary>
    private string? _busyKind;

    // Marshals to the UI thread: the extraction engine logs from a background thread (see
    // Engine.ExtractConsolidated), and the shell may only be touched on the UI thread.
    //
    // `detail: true` marks a line as diagnostic — the page keeps it but hides it unless the user turned
    // the console's "Details" toggle on. The default is the user-facing level, so an unmarked call is
    // one a player is meant to read; anything naming an offset, an address, a class or a phase belongs
    // on the other side of the flag.
    //
    // Diagnostics are for RSL Companion admins only. For anyone else a detail line is dropped here,
    // before it reaches the page, the copyable log or a feedback report — not merely hidden. Before a
    // session exists nobody is known to be an admin yet, so those lines wait in a small buffer that
    // ApplyAdminState either hands to an admin or throws away.
    private void Log(string message, bool detail = false)
    {
        var at = DateTime.Now;
        if (detail && !IsAdmin)
        {
            if (_api.IsAuthenticated) return; // a known non-admin: never kept
            lock (_preAuthDetail)
            {
                if (_preAuthDetail.Count >= PreAuthDetailCap) _preAuthDetail.RemoveAt(0);
                _preAuthDetail.Add((at, message));
            }
            return;
        }
        if (InvokeRequired) BeginInvoke(() => Record(at, message, detail));
        else Record(at, message, detail);
    }

    /// <summary>
    /// Whether the signed-in user carries RSL Companion's admin claim. Read live off the session so it
    /// follows sign-in, sign-out and token refreshes without anything having to remember to update it.
    /// </summary>
    private bool IsAdmin => _api.Session?.IsAdmin == true;

    // Diagnostics logged before the session settled, held until we know whether they may be shown.
    private const int PreAuthDetailCap = 500;
    private readonly List<(DateTime At, string Message)> _preAuthDetail = new();

    // What "Copy log" and a feedback report read: this session's lines, as the page shows them, plus
    // where the most recent run (an export or a version setup) began. UI thread only.
    private const int LogRecordCap = 5000;
    private readonly List<(DateTime At, string Message, bool Detail)> _logRecord = new();
    private int _runStart = -1;
    private string? _runLabel;

    private void Record(DateTime at, string message, bool detail)
    {
        _logRecord.Add((at, message, detail));
        if (_logRecord.Count > LogRecordCap)
        {
            _logRecord.RemoveAt(0);
            if (_runStart > 0) _runStart--; // a run too long to hold whole keeps its newest lines
        }
        _shell.Log(message, detail, at);
    }

    /// <summary>Marks where a run starts, so "Copy log" and feedback attach that run and not the whole session.</summary>
    private void BeginRun(string label)
    {
        _runStart = _logRecord.Count;
        _runLabel = label;
    }

    /// <summary>
    /// Brings the admin-only surfaces in line with the current session: the Details toggle, the
    /// engine's on-disk run log, and the diagnostics already collected. Called on sign-in and sign-out.
    /// </summary>
    private void ApplyAdminState()
    {
        bool admin = IsAdmin;
        _shell.SetAdmin(admin);
        if (_publishMapItem is not null) _publishMapItem.Visible = admin;
        _shell.SetLogDetail(admin && UserSettings.Current.ActivityLogDetail);
#if EXTRACTION
        Engine.SetWriteLogFiles(admin);
#endif
        List<(DateTime At, string Message)> held;
        lock (_preAuthDetail) { held = new(_preAuthDetail); _preAuthDetail.Clear(); }

        if (admin)
        {
            foreach (var (at, message) in held) Record(at, message, detail: true);
            return;
        }

        // Not an admin (or no longer signed in): whatever diagnostics an earlier admin session left
        // behind go too, so the next person at this window cannot read them or copy them out.
        int before = _runStart < 0 ? 0 : _logRecord.Take(_runStart).Count(l => l.Detail);
        _logRecord.RemoveAll(l => l.Detail);
        if (_runStart >= 0) _runStart -= before;
        _shell.PurgeDetailLog();
    }

    /// <summary>The last run's lines (or the whole session's, before any run), as plain text with a header.</summary>
    private string LastRunLogText(int maxChars = int.MaxValue)
    {
        int from = _runStart >= 0 ? Math.Min(_runStart, _logRecord.Count) : 0;
        var lines = _logRecord.Skip(from).Select(l => $"[{l.At:HH:mm:ss}] {l.Message}").ToList();
        if (lines.Count == 0) return "";

        var header = $"RSL Companion Uploader v{AboutForm.DisplayVersion}"
#if EXTRACTION
                   + (_buildInfo is { } b ? $" · Raid {BuildLabel(b)}" : "")
#endif
                   + $" · {(_runLabel is null ? "this session" : $"last run: {_runLabel}")}"
                   + $" · {_logRecord[from].At:yyyy-MM-dd}";

        // Keep the newest lines when it has to be cut: the end of a run is where it went wrong.
        var body = new List<string>();
        int budget = maxChars - header.Length - 2;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            if (lines[i].Length + 1 > budget) { body.Insert(0, "…"); break; }
            budget -= lines[i].Length + 1;
            body.Insert(0, lines[i]);
        }
        return header + Environment.NewLine + string.Join(Environment.NewLine, body);
    }

    private void CopyLastRunLog()
    {
        var text = LastRunLogText();
        if (text.Length == 0) { _shell.SetCopyResult("Nothing to copy yet"); return; }
        try
        {
            Clipboard.SetText(text);
            _shell.SetCopyResult("Copied");
        }
        catch (Exception)
        {
            // Another app can hold the clipboard open for a moment; saying so beats a silent no-op.
            _shell.SetCopyResult("Couldn't copy — try again");
        }
    }

    // RaidTools' FeedbackController caps a message at 2000 characters, and an attached log at 400k.
    private const int FeedbackMaxChars = 2000;
    private const int FeedbackMaxLogChars = 400_000;

    /// <summary>
    /// What this install says about itself alongside feedback, so a report can be traced to the
    /// player and the build: the RSL Companion account is already on the request (the ID token), and
    /// this adds the game account being played, the uploader and Raid versions, and the OS. Nothing
    /// here is more than the Send feedback dialog tells the user it sends.
    /// </summary>
    private object FeedbackContext(bool withLog) => new
    {
        uploaderVersion = AboutForm.DisplayVersion,
#if EXTRACTION
        gameVersion = _buildInfo?.GameVersion,
        gameAccountId = _liveUserId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        gameAccountName = _liveName,
        gameStatus = _gameState.ToString(),
#endif
        lastRun = withLog ? _runLabel ?? "this session" : null,
        os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        locale = System.Globalization.CultureInfo.CurrentUICulture.Name,
        timeZone = TimeZoneInfo.Local.Id,
        installKind = PackagedAppInfo.IsPackaged ? "msix" : "installer",
    };

    private async Task SubmitFeedbackAsync(string category, string message, bool includeLog)
    {
        if (!_api.IsAuthenticated)
        {
            _shell.SetFeedbackResult(false, "Sign in to send feedback.");
            return;
        }

        message = message.Trim();
        if (message.Length > FeedbackMaxChars) message = message[..FeedbackMaxChars];
        if (message.Length < 5)
        {
            _shell.SetFeedbackResult(false, "Please write a little more — at least a few words.");
            return;
        }

        // The whole run, in its own field: the message cap no longer decides how much of it survives.
        string? log = includeLog ? LastRunLogText(FeedbackMaxLogChars) : null;
        if (log is { Length: 0 }) log = null;

        var result = await _api.SubmitFeedbackAsync(category, message, $"uploader v{AboutForm.DisplayVersion}",
            log, FeedbackContext(includeLog && log is not null));
        if (result.Detail is string d) Log($"Feedback response: {d}", detail: true);
        if (result.Success) Log(result.Message);
        _shell.SetFeedbackResult(result.Success, result.Message);
    }
}
