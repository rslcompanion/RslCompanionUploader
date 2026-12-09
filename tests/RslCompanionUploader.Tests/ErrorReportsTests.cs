using System.Net;
using System.Text;
using System.Text.Json;
using RslCompanionUploader.Api;
using RslCompanionUploader.Auth;
using Xunit;

namespace RslCompanionUploader.Tests;

/// <summary>
/// Opt-in error reports (RaidTools <c>docs/extractor-error-reports-brief.md</c>): the body matches the
/// contract, nothing identifying survives the scrub, the per-session limits hold, and a 404 or 429 is
/// quiet. No network: the API answers from a canned handler.
/// </summary>
public class ErrorReportsTests
{
    private sealed class Canned(params HttpStatusCode[] replies) : HttpMessageHandler
    {
        private int _next;
        public List<(string Url, string? Auth, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(replies[Math.Min(_next++, replies.Length - 1)])
            {
                Content = new StringContent("", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static RslCompanionApiClient Client(Canned handler, ApiTarget? target = null)
    {
        var http = new HttpClient(handler);
        var session = new AuthSession
        {
            IdToken = "id-token",
            RefreshToken = "refresh",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            Target = target ?? ApiTarget.Production,
        };
        return new RslCompanionApiClient(http, new AppConfig(), new FirebaseAuthClient(http), session);
    }

    private static ErrorReport Report(string code = "read.EngineException.0badf00d", string message = "boom") =>
        ErrorReports.Create("read", code, message, "at Somewhere()", "1.70.0", "11.95.0",
            "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", []);

    private static string Server => ApiTarget.Production.ApiBaseUrl;

    [Fact]
    public void A_stack_with_a_user_path_comes_out_as_USERPROFILE()
    {
        const string stack = """
            System.IO.IOException: The process cannot access the file 'C:\Users\Magik Wolf\AppData\Local\RslCompanion\calibrated-offsets.json'
               at RslCompanionUploader.AtomicFile.Write(String path) in C:\Users\Magik Wolf\src\AtomicFile.cs:line 42
               at Other() in c:/users/someone.else/repo/File.cs:line 7
               at Long() in \\?\D:\Users\x\y.cs:line 1
            """;
        var scrubbed = ErrorReports.Scrub(stack, []);

        Assert.DoesNotContain("Magik Wolf", scrubbed);
        Assert.DoesNotContain("someone.else", scrubbed);
        Assert.DoesNotContain(@"Users\x", scrubbed);
        Assert.Contains(@"%USERPROFILE%\AppData\Local\RslCompanion\calibrated-offsets.json", scrubbed);
        Assert.Contains(@"%USERPROFILE%\src\AtomicFile.cs:line 42", scrubbed);
        Assert.Contains("%USERPROFILE%/repo/File.cs:line 7", scrubbed);
    }

    [Fact]
    public void This_machines_own_profile_and_user_name_are_scrubbed()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var scrubbed = ErrorReports.Scrub($@"at X() in {profile}\code\X.cs:line 3 for {Environment.UserName}", []);

        Assert.DoesNotContain(profile, scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"%USERPROFILE%\code\X.cs:line 3", scrubbed);
        if (Environment.UserName.Length >= 3)
            Assert.DoesNotContain(" for " + Environment.UserName, scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Account_ids_names_emails_tokens_and_addresses_do_not_survive()
    {
        const string text = "Account 95604564 \"Magikwolf\" (player@example.com) failed at 0x7FF6A2B4C010 "
            + "+0x58; Bearer eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxMjM0NSJ9.c2lnbmF0dXJl "
            + "rslcompanion-extractor://sync?code=AbCdEf123456&api=x uid=Zq9xR2vT8yL3mN5pK7wB1cD4eF6g";
        var scrubbed = ErrorReports.Scrub(text, ["Magikwolf", "95604564"]);

        foreach (var leak in new[] { "95604564", "Magikwolf", "player@example.com", "7FF6A2B4C010", "0x58",
                     "eyJhbGci", "AbCdEf123456", "Zq9xR2vT8yL3mN5pK7wB1cD4eF6g" })
            Assert.DoesNotContain(leak, scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("failed at", scrubbed);
    }

    [Fact]
    public void The_body_matches_the_contract()
    {
        var long_ = new string('x', 9000);
        var report = ErrorReports.Create("read", "read.EngineException.deadbeef", long_, long_, "1.70.0", "11.95.0",
            "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", [],
            new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.FromHours(2)));

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(report));
        var root = doc.RootElement;
        Assert.Equal(
            ["uploaderVersion", "gameVersion", "gameBuildHash", "stage", "errorCode", "message", "stack", "os", "occurredAt"],
            root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("abcdef0123456789", root.GetProperty("gameBuildHash").GetString());
        Assert.Equal("read", root.GetProperty("stage").GetString());
        Assert.True(root.GetProperty("message").GetString()!.Length <= 500);
        Assert.True(root.GetProperty("stack").GetString()!.Length <= 4000);
        Assert.True(root.GetProperty("os").GetString()!.Length <= 64);
        Assert.StartsWith("Windows ", root.GetProperty("os").GetString());
        Assert.Equal(TimeSpan.Zero, root.GetProperty("occurredAt").GetDateTimeOffset().Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero), root.GetProperty("occurredAt").GetDateTimeOffset());
        Assert.True(Encoding.UTF8.GetByteCount(doc.RootElement.GetRawText()) < 16 * 1024);
    }

    [Fact]
    public void An_unknown_stage_is_other_and_a_missing_build_is_null()
    {
        var report = ErrorReports.Create("memory", "x", "m", null, "1.70.0", null, null, []);
        Assert.Equal("other", report.Stage);
        Assert.Null(report.GameBuildHash);
        Assert.Null(report.GameVersion);
        Assert.Null(report.Stack);
    }

    [Fact]
    public void The_same_failure_with_different_numbers_groups_under_one_code()
    {
        var a = ErrorReports.CodeFor("read", "EngineException", "Offset discovery failed at 0x1F00A0 after 12 tries");
        var b = ErrorReports.CodeFor("read", "EngineException", "Offset discovery failed at 0x7FF000 after 3 tries");
        var c = ErrorReports.CodeFor("read", "EngineException", "Failed to resolve UserContext");
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.True(a.Length <= ErrorReports.MaxErrorCode);
    }

    [Fact]
    public async Task A_report_goes_to_the_sessions_api_with_its_bearer()
    {
        var handler = new Canned(HttpStatusCode.Accepted);
        var reports = new ErrorReports(Client(handler, ApiTarget.Dev).SendErrorReportAsync);

        var report = Report();
        Assert.True(reports.Admit(report, ApiTarget.Dev.ApiBaseUrl));
        Assert.Equal(ErrorReportOutcome.Sent, await reports.SendAsync(report, ApiTarget.Dev.ApiBaseUrl));

        var only = Assert.Single(handler.Requests);
        Assert.Equal($"{ApiTarget.Dev.ApiBaseUrl}/api/extractor/errors", only.Url);
        Assert.Equal("Bearer id-token", only.Auth);
        Assert.Contains("\"errorCode\":\"read.EngineException.0badf00d\"", only.Body);
    }

    [Fact]
    public async Task A_404_means_not_live_and_nothing_more_goes_to_that_api_this_session()
    {
        var handler = new Canned(HttpStatusCode.NotFound);
        var reports = new ErrorReports(Client(handler).SendErrorReportAsync);

        var first = Report("read.a");
        Assert.True(reports.Admit(first, Server));
        Assert.Equal(ErrorReportOutcome.Unavailable, await reports.SendAsync(first, Server));

        var second = Report("read.b");
        Assert.False(reports.Admit(second, Server));
        Assert.Equal(ErrorReportOutcome.Unavailable, await reports.SendAsync(second, Server));
        Assert.Single(handler.Requests);

        // Another API is a different question.
        Assert.False(reports.IsUnavailable(ApiTarget.Dev.ApiBaseUrl));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task A_refusal_is_dropped_quietly_and_does_not_stop_later_reports(HttpStatusCode status)
    {
        var handler = new Canned(status, HttpStatusCode.Accepted);
        var reports = new ErrorReports(Client(handler).SendErrorReportAsync);

        var first = Report("read.a");
        Assert.True(reports.Admit(first, Server));
        Assert.Equal(ErrorReportOutcome.Dropped, await reports.SendAsync(first, Server));

        var second = Report("read.b");
        Assert.True(reports.Admit(second, Server));
        Assert.Equal(ErrorReportOutcome.Sent, await reports.SendAsync(second, Server));
    }

    [Fact]
    public async Task A_network_failure_never_throws()
    {
        var reports = new ErrorReports((_, _) => throw new HttpRequestException("no route"));
        var report = Report();
        Assert.True(reports.Admit(report, Server));
        Assert.Equal(ErrorReportOutcome.Dropped, await reports.SendAsync(report, Server));
    }

    [Fact]
    public void One_report_per_distinct_error_and_ten_per_session()
    {
        var reports = new ErrorReports((_, _) => Task.FromResult(202));

        Assert.True(reports.Admit(Report("read.same"), Server));
        Assert.False(reports.Admit(Report("read.same"), Server));

        for (int i = 1; i < ErrorReports.MaxPerSession; i++)
            Assert.True(reports.Admit(Report($"read.{i}"), Server));
        Assert.False(reports.Admit(Report("read.eleventh"), Server));
    }

    [Theory]
    [InlineData("500 Internal Server Error, gzip 0.4 MB: {}", 500)]
    [InlineData("404 from /api/sync/consolidated/raw, gzip: ", 404)]
    [InlineData("No such host is known.", null)]
    [InlineData(null, null)]
    [InlineData("4000 things", null)]
    public void The_upload_status_is_read_off_the_detail_line(string? detail, int? expected)
        => Assert.Equal(expected, Forms.MainForm.UploadStatus(detail));
}
