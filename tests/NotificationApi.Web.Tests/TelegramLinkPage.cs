using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Domain.Notifications;
using NotificationApi.Domain.Recipients;
using NotificationApi.Infrastructure.Persistence;
using NotificationApi.Web.Tests.Components;

namespace NotificationApi.Web.Tests;

/// <summary>The link a contact page shows after <b>Link Telegram</b>: the t.me URL, its token and the status URL it polls.</summary>
internal sealed partial record TelegramLinkPage(string Html, string Url, string Token, string StatusPath)
{
    /// <summary>Presses <b>Link Telegram</b> (or <b>Re-link</b>) on the contact page; the panel is in the response, with no redirect.</summary>
    public static async Task<TelegramLinkPage> CreateAsync(UiClient ui, string contact)
    {
        using var response = await ui.PostAsync($"/contacts/{contact}", "link-telegram");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, "the link is shown in the response, not behind a redirect");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var link = Link().Match(html);
        link.Success.ShouldBeTrue("the page shows the t.me link");
        var status = StatusUrl().Match(html);
        status.Success.ShouldBeTrue("the panel names its status URL");
        return new TelegramLinkPage(html, link.Value, link.Groups["token"].Value, status.Groups["url"].Value);
    }

    /// <summary>A contact's stored Telegram endpoint, read from the database.</summary>
    public static async Task<Endpoint?> EndpointAsync(IServiceProvider services, string contact)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        var found = await db.Contacts.AsNoTracking().SingleAsync(c => c.Handle == Handle.Contact(contact), TestContext.Current.CancellationToken);
        return found.EndpointFor(ChannelType.Telegram);
    }

    [GeneratedRegex(@"https://t\.me/[A-Za-z0-9_]+\?start=(?<token>[A-Za-z0-9_-]{43})")]
    private static partial Regex Link();

    [GeneratedRegex("data-status-url=\"(?<url>[^\"]+)\"")]
    private static partial Regex StatusUrl();
}
