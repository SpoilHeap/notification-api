using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using NotificationApi.Application.Discovery;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace NotificationApi.Web.Tests.Components;

/// <summary>
/// <strong>Rotate token</strong> on the Integration page (spec §8.3 "Rotation", AC75): a confirmation first, then the old
/// token stops working at once, discovery is re-published (against a WireMock Supervisor) and the outcome is shown after
/// Post/Redirect/Get. Audited (AC82), never with a token in the page, the audit log or the logs (AC74), and behind
/// antiforgery (AC83).
/// </summary>
public sealed class IntegrationRotationTests : IDisposable
{
    private const string Page = "/integration";
    private const string ConfirmPage = "/integration?rotate=confirm";
    private const string FormName = "rotate-api-token";

    private readonly WireMockServer _supervisor = WireMockServer.Start();

    [Fact]
    public async Task The_page_offers_rotation_behind_a_confirmation_that_changes_nothing()
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);
        var token = await factory.GetApiTokenAsync();

        var page = await ui.GetAsync(Page);
        page.ShouldContain("<a class=\"button secondary\" href=\"integration?rotate=confirm\" data-testid=\"rotate-token\">Rotate token…</a>");
        page.ShouldNotContain("data-testid=\"rotate-confirm\"");

        var confirm = await ui.GetAsync(ConfirmPage);
        confirm.ShouldContain("data-testid=\"rotate-confirm\"");
        confirm.ShouldContain("The current token stops working immediately.");
        confirm.ShouldContain("<button type=\"submit\" class=\"danger\">Rotate token</button>");
        confirm.ShouldContain("<a href=\"integration\">Cancel</a>");
        confirm.ShouldNotContain("data-testid=\"rotate-token\"");

        (await factory.GetApiTokenAsync()).ShouldBe(token, "showing the confirmation must not rotate");
    }

    [Fact]
    public async Task AC75_Outside_ha_os_rotation_holds_and_the_page_says_to_re_authenticate_with_the_revealed_token()
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);
        using var api = factory.CreateClient();
        (await factory.Services.WaitForDiscoveryAsync()).State.ShouldBe(DiscoveryState.Skipped);
        var old = await factory.GetApiTokenAsync();
        (await PingAsync(api, old)).ShouldBe(HttpStatusCode.OK);

        var page = await RotateAsync(ui);

        var current = await factory.GetApiTokenAsync();
        current.ShouldNotBe(old);
        (await PingAsync(api, old)).ShouldBe(HttpStatusCode.Unauthorized);
        (await PingAsync(api, current)).ShouldBe(HttpStatusCode.OK);

        page.ShouldContain("<p class=\"notice warning\" role=\"alert\" data-testid=\"rotate-result\">");
        page.ShouldContain("discovery isn't available");
        page.ShouldContain("It will ask you to re-authenticate the integration");
        page.ShouldContain("Reveal API token");
        page.ShouldNotContain(current);
        page.ShouldNotContain(old);

        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).ShouldHaveSingleItem()
            .ShouldBe("Alice | Rotate | ApiToken home_assistant | API token rotated on the Integration page");
        factory.Logs.Entries.ShouldContain(e => e.StartsWith("Information", StringComparison.Ordinal) && e.Contains("was rotated", StringComparison.Ordinal) && e.Contains(NotificationApiFactory.HaUserId, StringComparison.Ordinal));
        factory.Logs.Entries.ShouldNotContain(e => e.Contains(old, StringComparison.Ordinal) || e.Contains(current, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC75_Rotation_republishes_discovery_with_the_new_token_and_reports_it()
    {
        AnswerSupervisor(200, """{"result":"ok","data":{"uuid":"5c0e0a7f1b6d4f0e8a3b9c2d1e0f4a5b"}}""");
        await using var factory = new NotificationApiFactory();
        await using var app = WithSupervisor(factory);
        using var ui = UiClient.For(app);
        (await app.Services.WaitForDiscoveryAsync()).State.ShouldBe(DiscoveryState.Published);
        var old = await app.Services.GetApiTokenAsync();

        var page = await RotateAsync(ui);

        var current = await app.Services.GetApiTokenAsync();
        current.ShouldNotBe(old);
        var bodies = _supervisor.LogEntries.Select(e => e.RequestMessage!.Body!).ToList();
        bodies.Count.ShouldBe(2); // start-up, then the rotation
        TokenIn(bodies[0]).ShouldBe(old);
        using (var rotated = JsonDocument.Parse(bodies[1]))
        {
            rotated.RootElement.GetProperty("service").GetString().ShouldBe("notification_api");
            rotated.RootElement.GetProperty("config").GetProperty("host").GetString().ShouldBe("notification-api-test");
            rotated.RootElement.GetProperty("config").GetProperty("port").GetInt32().ShouldBe(8080);
        }

        TokenIn(bodies[1]).ShouldBe(current);
        page.ShouldContain("<p class=\"notice success\" role=\"status\" data-testid=\"rotate-result\">");
        page.ShouldContain("discovery was re-published");
        page.ShouldContain("<code>5c0e0a7f1b6d4f0e8a3b9c2d1e0f4a5b</code>");
        page.ShouldNotContain(current);
        factory.Logs.Entries.ShouldNotContain(e => e.Contains(old, StringComparison.Ordinal) || e.Contains(current, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC75_A_failed_republish_is_shown_with_the_reveal_fallback_and_the_rotation_holds()
    {
        AnswerSupervisor(200, """{"result":"ok","data":{"uuid":"5c0e0a7f1b6d4f0e8a3b9c2d1e0f4a5b"}}""");
        await using var factory = new NotificationApiFactory();
        await using var app = WithSupervisor(factory);
        using var ui = UiClient.For(app);
        using var api = app.CreateClient();
        (await app.Services.WaitForDiscoveryAsync()).State.ShouldBe(DiscoveryState.Published);
        var old = await app.Services.GetApiTokenAsync();
        _supervisor.Reset();
        AnswerSupervisor(503, "Supervisor is restarting");

        var page = await RotateAsync(ui);

        _supervisor.LogEntries.ShouldHaveSingleItem("a rotation makes one attempt");
        var current = await app.Services.GetApiTokenAsync();
        (await PingAsync(api, old)).ShouldBe(HttpStatusCode.Unauthorized);
        (await PingAsync(api, current)).ShouldBe(HttpStatusCode.OK);
        page.ShouldContain("<p class=\"notice warning\" role=\"alert\" data-testid=\"rotate-result\">");
        page.ShouldContain("discovery couldn't be re-published");
        page.ShouldContain("<span class=\"badge danger\" data-testid=\"discovery-state\">Failed</span>");
        page.ShouldContain("<dd data-testid=\"discovery-error\">The Supervisor returned HTTP 503: Supervisor is restarting</dd>");
        page.ShouldContain("Reveal API token");
    }

    [Fact]
    public async Task AC83_Rotation_without_an_antiforgery_token_is_rejected_and_changes_nothing()
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);
        var token = await factory.GetApiTokenAsync();

        using var response = await ui.PostAsync(ConfirmPage, FormName, antiforgery: false);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await factory.GetApiTokenAsync()).ShouldBe(token);
        (await ui.GetAsync("/audit")).ShouldNotContain("Rotate");
    }

    [Fact]
    public async Task AC80_Rotation_is_not_reachable_outside_ingress()
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);
        var form = IntegrationPageTests.ParseForm(await ui.GetAsync(ConfirmPage), FormName);
        var token = await factory.GetApiTokenAsync();
        using var client = factory.CreateClient();

        using var request = NotificationApiFactory.IngressRequest(HttpMethod.Post, ConfirmPage, NotificationApiFactory.OtherIp);
        request.Content = new FormUrlEncodedContent(form);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.GetApiTokenAsync()).ShouldBe(token);
    }

    public void Dispose() => _supervisor.Dispose();

    /// <summary>Confirms the rotation, checks the Post/Redirect/Get and returns the page it redirects to.</summary>
    private static async Task<string> RotateAsync(UiClient ui)
    {
        using var response = await ui.PostAsync(ConfirmPage, FormName);
        response.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        var location = response.Headers.Location.ShouldNotBeNull().OriginalString;
        location.ShouldBe("/integration?rotated=1");
        return WebUtility.HtmlDecode(await ui.GetAsync(location));
    }

    private static async Task<HttpStatusCode> PingAsync(HttpClient api, string token)
    {
        using var request = TestRequests.Api(HttpMethod.Get, "/api/v1/ping", token);
        using var response = await api.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    private static string? TokenIn(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("config").GetProperty("token").GetString();
    }

    private WebApplicationFactory<Program> WithSupervisor(NotificationApiFactory factory) =>
        factory.WithWebHostBuilder(b => b
            .UseSetting("SUPERVISOR_TOKEN", "sup-token")
            .UseSetting("Supervisor:BaseUrl", _supervisor.Url)
            .UseSetting("Discovery:MaxAttempts", "1"));

    private void AnswerSupervisor(int status, string body) =>
        _supervisor
            .Given(Request.Create().WithPath("/discovery").UsingPost().WithHeader("Authorization", "Bearer sup-token"))
            .RespondWith(Response.Create().WithStatusCode(status).WithBody(body));
}
