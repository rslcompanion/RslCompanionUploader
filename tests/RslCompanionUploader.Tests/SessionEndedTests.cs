using System.Net;
using RslCompanionUploader.Api;
using RslCompanionUploader.Auth;
using Xunit;

namespace RslCompanionUploader.Tests;

/// <summary>
/// Signing out on the website revokes every session of that user, this app's included, and the app
/// finds out on its next token refresh. It must then say its session ended and hand the sign-out to
/// the window, never tell the user to relaunch from the website, and never treat a network blip as
/// the end. No network: Firebase answers from a canned handler.
/// </summary>
public class SessionEndedTests
{
    private sealed class Canned(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private static (RslCompanionApiClient Api, AuthSession Session, Canned Handler) Client(HttpStatusCode status, string body)
    {
        var handler = new Canned(status, body);
        var http = new HttpClient(handler);
        var config = new AppConfig();
        var session = new AuthSession
        {
            IdToken = "expired",
            RefreshToken = "revoked",
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5), // forces a refresh before the call
            Target = ApiTarget.BuiltIn(config),
        };
        return (new RslCompanionApiClient(http, config, new FirebaseAuthClient(http), session), session, handler);
    }

    private static string FirebaseError(string code) => "{\"error\":{\"message\":\"" + code + "\"}}";

    [Theory]
    [InlineData("TOKEN_EXPIRED")]           // revoked: the website's sign-out
    [InlineData("INVALID_REFRESH_TOKEN")]
    [InlineData("USER_NOT_FOUND")]
    public async Task A_refused_refresh_ends_the_session_and_says_so(string code)
    {
        var (api, session, handler) = Client(HttpStatusCode.BadRequest, FirebaseError(code));
        AuthSession? ended = null;
        api.SessionEnded += s => ended = s;

        var error = await Assert.ThrowsAsync<SessionEndedException>(() => api.GetAccountsAsync());

        Assert.Same(session, ended);
        Assert.Equal(FirebaseAuthClient.SessionEndedMessage, error.Message);
        Assert.DoesNotContain("Launch the Extractor", error.Message);
        Assert.Equal(1, handler.Calls); // the API itself was never called with a dead token
        // Signing out is the window's job, after it checks this is still the live session.
        Assert.Same(session, api.Session);
    }

    [Fact]
    public async Task A_server_error_is_not_the_end_of_the_session()
    {
        var (api, _, _) = Client(HttpStatusCode.ServiceUnavailable, "unavailable");
        var raised = false;
        api.SessionEnded += _ => raised = true;

        var error = await Assert.ThrowsAsync<FirebaseAuthException>(() => api.GetAccountsAsync());

        Assert.False(raised);
        Assert.Equal("HTTP 503", error.Code);
    }

    [Fact]
    public async Task A_disabled_account_keeps_its_own_sentence()
    {
        var (api, _, _) = Client(HttpStatusCode.BadRequest, FirebaseError("USER_DISABLED"));

        var error = await Assert.ThrowsAsync<SessionEndedException>(() => api.GetAccountsAsync());

        Assert.Equal("This account has been disabled.", error.Message);
    }

    [Fact]
    public void An_interrupted_update_waits_for_the_next_sign_in()
    {
        var now = new DateTime(2026, 12, 4, 11, 27, 8, DateTimeKind.Utc);
        var r = new SiteUpdateRequest();
        r.Request(now, resume: true);

        Assert.True(r.IsResume);
        Assert.Equal(SiteUpdateRequest.Decision.Wait, r.Evaluate(now.AddMinutes(1), signedIn: false, idle: true, accountReadable: true));
        Assert.Equal(SiteUpdateRequest.Decision.Run, r.Evaluate(now.AddMinutes(2), signedIn: true, idle: true, accountReadable: true));
        Assert.False(r.IsResume);
    }
}
