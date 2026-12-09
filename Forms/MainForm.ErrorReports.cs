using RslCompanionUploader.Api;

namespace RslCompanionUploader.Forms;

/// <summary>
/// Opt-in error reports (RaidTools brief <c>docs/extractor-error-reports-brief.md</c>): when reading the
/// game, the memory map, an upload or the website sign-in fails, and the user has agreed, the app tells
/// RSL Companion what broke, so a game patch that breaks reading is found the day it lands rather than
/// from the one player who writes in.
///
/// <para>The consent rules, which are legal rather than taste: off by default; asked once, on the
/// first failure, with Always / Just this once / No; changeable at any time from Actions ▸ Send error
/// reports automatically; and nothing is sent before the user answers. A report carries the app and
/// game versions and the technical error, never account data (<see cref="ErrorReports.Create"/>).</para>
///
/// <para>It never blocks or slows the work that failed: the question is deferred to the message loop,
/// and the send is fire-and-forget. Reports from a failure while signed out wait in memory for a
/// session, since there is no token to send them with, and are dropped when the app closes.</para>
/// </summary>
public sealed partial class MainForm
{
    private ErrorReports? _errorReportsBacking;
    private ErrorReports ErrorReporter => _errorReportsBacking ??= new ErrorReports(_api.SendErrorReportAsync);

    /// <summary>Actions ▸ Send error reports automatically.</summary>
    private ToolStripMenuItem? _errorReportsItem;

    /// <summary>The question was put this session (answered "Just this once", or still on screen).</summary>
    private bool _errorReportsAsked;

    /// <summary>Reports admitted while signed out, or while the question was open; sent or dropped later.</summary>
    private readonly List<ErrorReport> _heldErrorReports = [];

    /// <summary>Reports the user agreed to send, waiting only for a session.</summary>
    private readonly List<ErrorReport> _consentedErrorReports = [];

    private ToolStripMenuItem BuildErrorReportsItem()
    {
        // CheckOnClick flips the tick before the handler runs, so the handler reads it.
        _errorReportsItem = new ToolStripMenuItem("Send &error reports automatically", null,
            (_, _) => SetErrorReports(_errorReportsItem!.Checked, announce: true))
        {
            Name = "errorReports",
            CheckOnClick = true,
            Checked = UserSettings.Current.ErrorReports,
        };
        return _errorReportsItem;
    }

    /// <summary>
    /// Stores the answer; toggling the menu item counts as answering, so nobody is asked about
    /// something they already set.
    /// </summary>
    private void SetErrorReports(bool enabled, bool announce)
    {
        UserSettings.Current.ErrorReports = enabled;
        UserSettings.Current.ErrorReportsChosen = true;
        UserSettings.Current.Save();
        if (_errorReportsItem is not null) _errorReportsItem.Checked = enabled;
        if (announce)
            Log(enabled
                ? "Error reports are on: when something fails, this app tells RSL Companion what broke, never your account data."
                : "Error reports are off.");
    }

    /// <summary>A failure carried by an exception. Its type and message group it; its stack goes along.</summary>
    private void ReportError(string stage, Exception ex)
        => ReportError(stage, ErrorReports.CodeFor(stage, ex), $"{ex.GetType().Name}: {ex.Message}", ex.ToString());

    /// <summary>
    /// Offers one failure for reporting. Safe to call from any failure path: it returns at once, and
    /// what happens next depends only on the stored choice.
    /// </summary>
    private void ReportError(string stage, string errorCode, string message, string? stack)
    {
        try
        {
            if (UserSettings.Current is { ErrorReportsChosen: true, ErrorReports: false }) return;

            var report = ErrorReports.Create(stage, errorCode, message, stack,
                AboutForm.DisplayVersion, CurrentGameVersion(), CurrentGameHash(), SensitiveStrings());

            // A session's API is where it would go; signed out, the check waits for one.
            var server = _api.Session?.Target.ApiBaseUrl ?? "";
            if (_api.Session is not null && ErrorReporter.IsUnavailable(server)) return;
            if (!ErrorReporter.Admit(report, server)) return;

            if (UserSettings.Current.ErrorReportsChosen)
            {
                Consented(report);
                return;
            }

            // Unanswered. One question per session: after "Just this once", later failures of the
            // same session are not sent, and the question comes back next session.
            if (_errorReportsAsked)
            {
                if (_errorReportsDialogOpen) _heldErrorReports.Add(report);
                return;
            }
            _errorReportsAsked = true;
            _heldErrorReports.Add(report);
            // Deferred: the failing flow finishes (and frees the window) before a modal question opens,
            // and this may be called from inside a WebView2 callback, where a modal crashes the host.
            BeginInvoke(AskErrorReports);
        }
        catch
        {
            // Reporting must never be why something else fails.
        }
    }

    private bool _errorReportsDialogOpen;

    /// <summary>The one-time question. Nothing is sent before it is answered.</summary>
    private void AskErrorReports()
    {
        var always = new TaskDialogCommandLinkButton("Always",
            "Send a report whenever something fails. Change it any time in Actions ▸ Send error reports automatically.");
        var once = new TaskDialogCommandLinkButton("Just this once",
            "Send this report only, and ask again next time.");
        var no = new TaskDialogCommandLinkButton("No",
            "Send nothing. Change it any time in Actions ▸ Send error reports automatically.");
        var page = new TaskDialogPage
        {
            Caption = "RSL Companion",
            Heading = "Send error reports to RSL Companion so we can fix this?",
            Text = "They contain the app and game versions and the technical error, never your account data.",
            Icon = TaskDialogIcon.Information,
            AllowCancel = true, // closing it is "No" for now, and it asks again next session
            Buttons = { always, once, no },
            DefaultButton = once,
        };

        TaskDialogButton answer;
        _errorReportsDialogOpen = true;
        try { answer = TaskDialog.ShowDialog(this, page); }
        finally { _errorReportsDialogOpen = false; }

        var held = _heldErrorReports.ToList();
        _heldErrorReports.Clear();

        if (answer == always)
        {
            SetErrorReports(true, announce: false);
            foreach (var r in held) Consented(r);
        }
        else if (answer == once)
        {
            // This one: the failure the question was about. Others that arrived meanwhile were not.
            if (held.Count > 0) Consented(held[0]);
        }
        else if (answer == no)
        {
            SetErrorReports(false, announce: false);
        }
        // Closed without an answer: nothing stored, nothing sent.
    }

    /// <summary>Sends now when there is a session, else keeps it for the next sign-in.</summary>
    private void Consented(ErrorReport report)
    {
        if (_api.Session is not { } session)
        {
            if (_consentedErrorReports.Count < ErrorReports.MaxPerSession) _consentedErrorReports.Add(report);
            return;
        }
        _ = SendErrorReportAsync(report, session.Target.ApiBaseUrl);
    }

    /// <summary>Called on sign-in: sends what the user agreed to while signed out.</summary>
    private void FlushErrorReports()
    {
        if (_consentedErrorReports.Count == 0 || _api.Session is not { } session) return;
        var pending = _consentedErrorReports.ToList();
        _consentedErrorReports.Clear();
        // A "No" given since means no, whatever was agreed before.
        if (UserSettings.Current is { ErrorReportsChosen: true, ErrorReports: false }) return;
        foreach (var r in pending) _ = SendErrorReportAsync(r, session.Target.ApiBaseUrl);
    }

    private async Task SendErrorReportAsync(ErrorReport report, string server)
    {
        var outcome = await ErrorReporter.SendAsync(report, server).ConfigureAwait(false);
        // Diagnostics only: a report is the app's business, and a 404 (not live yet) must show nothing.
        try { BeginInvoke(() => Log($"Error report {report.ErrorCode}: {outcome}.", detail: true)); }
        catch { /* window gone */ }
    }

    private string? CurrentGameVersion()
    {
#if EXTRACTION
        return _buildInfo?.GameVersion;
#else
        return null;
#endif
    }

    private string? CurrentGameHash()
    {
#if EXTRACTION
        return _buildInfo?.GameAssemblyHash;
#else
        return null;
#endif
    }

    /// <summary>What this session knows that identifies someone, replaced wherever a report quotes it.</summary>
    private IEnumerable<string?> SensitiveStrings()
    {
#if EXTRACTION
        yield return _liveName;
        yield return _liveUserId?.ToString(System.Globalization.CultureInfo.InvariantCulture);
#endif
        if (_api.Session is { } s)
        {
            yield return s.Email;
            yield return s.DisplayName;
            yield return s.Uid;
        }
    }
}
