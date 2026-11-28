using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using TestContext = Xunit.TestContext;

namespace NotificationApi.Web.Tests.Components;

/// <summary>
/// Telegram on the contact page (spec §6 "Linking", "Unlinking", "Contact page"; AC60, AC53, AC83): the Link button,
/// the link panel with its QR code and status polling, the Linked state, and Remove.
/// </summary>
public sealed class TelegramContactPageTests : IDisposable
{
    private readonly FakeTelegram _telegram = new();

    [Fact]
    public async Task Without_a_bot_token_the_button_is_disabled_and_points_to_settings()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);

        var page = await ui.CreateContactAsync("alice", "Alice");

        page.ShouldContain("<span class=\"badge\">Not linked</span>");
        page.ShouldContain("disabled aria-describedby=\"telegram-hint\" data-testid=\"link-telegram\">Link Telegram</button>");
        page.ShouldContain("<a href=\"settings\">Set the Telegram bot token on Settings first</a>");
        page.ShouldNotContain("coming soon");
        page.ShouldNotContain("remove-telegram");

        // A post anyway (e.g. a stale page) shows the same message instead of a link.
        var html = await ui.SubmitInvalidAsync("/contacts/alice", "link-telegram");
        html.ShouldContain("data-testid=\"error-telegram_link\"");
        html.ShouldContain("Set the Telegram bot token on Settings first.");
        html.ShouldNotContain("t.me/");
    }

    [Fact]
    public async Task AC60_Link_telegram_shows_the_link_a_copy_button_and_a_qr_code_and_polls_its_status()
    {
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        var page = await ui.CreateContactAsync("alice", "Alice");
        page.ShouldContain("<button type=\"submit\" aria-describedby=\"telegram-hint\" data-testid=\"link-telegram\">Link Telegram</button>");

        var link = await TelegramLinkPage.CreateAsync(ui, "alice");

        link.Url.ShouldBe($"https://t.me/home_alerts_bot?start={link.Token}");
        link.Html.ShouldContain($"value=\"{link.Url}\" aria-label=\"Telegram link\"");
        link.Html.ShouldContain("<button type=\"button\" class=\"secondary\" data-copy>Copy</button>");
        link.Html.ShouldContain("<svg xmlns=\"http://www.w3.org/2000/svg\" class=\"qr\" viewBox=\"0 0 ");
        link.Html.ShouldContain("data-testid=\"telegram-qr\"");
        link.Html.ShouldMatch("<path d=\"(M\\d+ \\d+h\\d+v1h-\\d+z)+\" fill=\"#000\"");
        link.StatusPath.ShouldMatch("^contacts/alice/telegram-link/[0-9a-f]{32}$"); // relative: resolved against <base href> (Ingress)
        link.Html.ShouldMatch("<script src=\"telegram-link[^\"]*\\.js\"></script>");
        link.Html.ShouldContain("It works once, until ");
        link.Html.ShouldNotContain("cdn");

        var status = await GetStatusAsync(factory, "/" + link.StatusPath);
        status.GetProperty("state").GetString().ShouldBe("pending");
    }

    [Fact]
    public async Task The_qr_code_encodes_the_link()
    {
        // Same text, same matrix: the SVG is a pure function of the link, so check it against QRCoder directly.
        using var data = QRCoder.QRCodeGenerator.GenerateQrCode("https://t.me/home_alerts_bot?start=abc", QRCoder.QRCodeGenerator.ECCLevel.M);
        await using var context = new BunitContext();
        var svg = context.Render<NotificationApi.Web.Components.Shared.QrCode>(p => p.Add(q => q.Text, "https://t.me/home_alerts_bot?start=abc"));

        var size = data.ModuleMatrix.Count;
        svg.Find("svg").GetAttribute("viewBox").ShouldBe($"0 0 {size} {size}");
        var d = svg.Find("path").GetAttribute("d")!;
        var dark = data.ModuleMatrix.Sum(row => row.Cast<bool>().Count(b => b));
        System.Text.RegularExpressions.Regex.Matches(d, @"h(\d+)").Sum(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ShouldBe(dark);
    }

    [Fact]
    public async Task The_script_polls_every_2_seconds_relative_to_the_base_href_and_stops_when_done()
    {
        await using var factory = Factory();
        using var ui = UiClient.For(factory);

        var script = await ui.GetAsync("/telegram-link.js");

        script.ShouldContain("new URL(panel.dataset.statusUrl, document.baseURI)");
        script.ShouldContain("}, 2000);");
        script.ShouldContain("clearInterval(timer)");
        script.ShouldContain("navigator.clipboard.writeText");
        script.ShouldNotContain("http"); // no absolute URL, no CDN
    }

    [Fact]
    public async Task A_linked_contact_shows_linked_with_the_date_never_the_chat_id_and_can_route_and_relink()
    {
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        _telegram.SendMessageToBot(734118652, $"/start {link.Token}");
        await WaitForLinkedAsync(factory, "/" + link.StatusPath);

        var page = await ui.GetAsync("/contacts/alice?saved=telegram");

        page.ShouldContain("Telegram linked.");
        page.ShouldContain($"<span class=\"badge success\">Linked</span> <span class=\"hint\">on {DateTimeOffset.UtcNow:d MMM yyyy}</span>");
        page.ShouldNotContain("734118652");
        page.ShouldContain(">Re-link Telegram</button>");
        page.ShouldContain("name=\"route-high\" value=\"telegram\" aria-label=\"high via Telegram\" />");
        page = await ui.SubmitAsync("/contacts/alice", "set-routing", ("route-high", "telegram"));
        page.ShouldContain("aria-label=\"high via Telegram\" checked");
        (await ui.GetAsync("/contacts")).ShouldNotContain("734118652");
    }

    [Fact]
    public async Task Remove_telegram_deletes_the_endpoint_and_takes_it_out_of_routing()
    {
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        _telegram.SendMessageToBot(734118652, $"/start {link.Token}");
        await WaitForLinkedAsync(factory, "/" + link.StatusPath);
        await ui.SubmitAsync("/contacts/alice", "set-routing", ("route-high", "telegram"));
        var replies = _telegram.Sends.Count;

        var page = await ui.SubmitAsync("/contacts/alice", "remove-telegram");

        page.ShouldContain("Telegram removed.");
        page.ShouldContain("<span class=\"badge\">Not linked</span>");
        page.ShouldContain("name=\"route-high\" value=\"telegram\" aria-label=\"high via Telegram\" disabled");
        (await TelegramLinkPage.EndpointAsync(factory.Services, "alice")).ShouldBeNull();
        _telegram.Sends.Count.ShouldBe(replies, "the bot doesn't tell the person");
        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).First().ShouldBe("Alice | Delete | Endpoint contact:alice | Telegram endpoint removed (and from routing)");
    }

    [Fact]
    public async Task The_status_endpoint_is_ingress_only_and_unknown_links_are_not_found()
    {
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        await ui.CreateContactAsync("bob", "Bob");
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        using var client = factory.CreateClient();

        using (var outside = NotificationApiFactory.IngressRequest(HttpMethod.Get, "/" + link.StatusPath, NotificationApiFactory.OtherIp))
        using (var response = await client.SendAsync(outside, TestContext.Current.CancellationToken))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        using (var api = TestRequests.Api(HttpMethod.Get, "/" + link.StatusPath, await factory.GetApiTokenAsync()))
        using (var response = await client.SendAsync(api, TestContext.Current.CancellationToken))
        {
            response.IsSuccessStatusCode.ShouldBeFalse("the API token doesn't open UI endpoints");
        }

        foreach (var path in new[] { link.StatusPath.Replace("alice", "bob", StringComparison.Ordinal), "contacts/alice/telegram-link/not-an-id", $"contacts/alice/telegram-link/{Guid.NewGuid():N}" })
        {
            using var request = NotificationApiFactory.IngressRequest(HttpMethod.Get, "/" + path);
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
        }

        await TelegramLinkPage.CreateAsync(ui, "alice"); // replaces the first link
        using (var replaced = NotificationApiFactory.IngressRequest(HttpMethod.Get, "/" + link.StatusPath))
        using (var response = await client.SendAsync(replaced, TestContext.Current.CancellationToken))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Under_the_ingress_path_the_panel_url_resolves_below_the_base_href()
    {
        const string Prefix = "/api/hassio_ingress/abc123";
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        using var client = factory.CreateClient();
        using var request = NotificationApiFactory.IngressRequest(HttpMethod.Get, "/contacts/alice");
        request.Headers.Add("X-Ingress-Path", Prefix);
        using var page = await client.SendAsync(request, TestContext.Current.CancellationToken);
        (await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain($"<base href=\"{Prefix}/\" />");

        // The browser resolves the relative status URL against the base href; Ingress strips the prefix again.
        new Uri(new Uri($"http://ha.local{Prefix}/"), link.StatusPath).AbsolutePath.ShouldBe($"{Prefix}/{link.StatusPath}");
        using var status = NotificationApiFactory.IngressRequest(HttpMethod.Get, "/" + link.StatusPath);
        status.Headers.Add("X-Ingress-Path", Prefix);
        using var response = await client.SendAsync(status, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
    }

    [Theory]
    [InlineData("link-telegram")]
    [InlineData("remove-telegram")]
    public async Task AC83_Telegram_forms_on_the_contact_page_reject_posts_without_an_antiforgery_token(string form)
    {
        await using var factory = await StartWithBotAsync();
        using var ui = UiClient.For(factory);
        await ui.CreateContactAsync("alice", "Alice");
        var link = await TelegramLinkPage.CreateAsync(ui, "alice");
        _telegram.SendMessageToBot(734118652, $"/start {link.Token}");
        await WaitForLinkedAsync(factory, "/" + link.StatusPath);

        using var response = await ui.PostAsync("/contacts/alice", form, antiforgery: false);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TelegramLinkPage.EndpointAsync(factory.Services, "alice")).ShouldNotBeNull();
    }

    public void Dispose() => _telegram.Dispose();

    internal static async Task<JsonElement> GetStatusAsync(NotificationApiFactory factory, string path)
    {
        using var client = factory.CreateClient();
        using var request = NotificationApiFactory.IngressRequest(HttpMethod.Get, path);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    internal static async Task WaitForLinkedAsync(NotificationApiFactory factory, string statusPath)
    {
        for (var i = 0; i < 500; i++)
        {
            if ((await GetStatusAsync(factory, statusPath)).GetProperty("state").GetString() == "linked")
            {
                return;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The link was never used.");
    }

    private NotificationApiFactory Factory()
    {
        var factory = new NotificationApiFactory();
        _telegram.UseIn(factory);
        return factory;
    }

    private async Task<NotificationApiFactory> StartWithBotAsync()
    {
        var factory = Factory();
        using var ui = UiClient.For(factory);
        await ui.SubmitAsync("/settings", "save-telegram", ("Telegram.BotToken", FakeTelegram.Token));
        return factory;
    }
}
