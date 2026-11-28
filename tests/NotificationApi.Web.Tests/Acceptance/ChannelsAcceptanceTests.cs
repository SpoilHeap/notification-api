using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Application.Settings;
using NotificationApi.Domain.Audit;

namespace NotificationApi.Web.Tests.Acceptance;

/// <summary>Spec §4.2 and §12.3 through <c>GET /api/v1/channels</c> (AC42).</summary>
public sealed class ChannelsAcceptanceTests
{
    private static readonly AuditActor Admin = new(NotificationApiFactory.HaUserId, "Admin");

    [Fact]
    public async Task AC42_With_no_credentials_saved_both_channels_are_not_configured()
    {
        await using var app = await DeliveryApp.StartAsync();

        (await ChannelsAsync(app)).ShouldBe(
            """{"channels":[{"name":"telegram","status":"not_configured"},{"name":"sms","status":"not_configured"}]}""");
    }

    [Fact]
    public async Task AC42_Sms_is_configured_once_an_sms_to_api_key_is_saved_and_not_after_it_is_removed()
    {
        await using var app = await DeliveryApp.StartAsync();

        await app.InScopeAsync(sp => sp.GetRequiredService<SaveSmsToSettings>()
            .HandleAsync(Admin, new SaveSmsToSettingsCommand("sk_test_1234567890abcdef", SenderId: null), CancellationToken.None));
        (await ChannelsAsync(app)).ShouldBe(
            """{"channels":[{"name":"telegram","status":"not_configured"},{"name":"sms","status":"configured"}]}""");

        await app.InScopeAsync(sp => sp.GetRequiredService<RemoveSmsToSettings>().HandleAsync(Admin, CancellationToken.None));
        (await ChannelsAsync(app)).ShouldContain("""{"name":"sms","status":"not_configured"}""");
    }

    [Fact]
    public async Task AC42_Telegram_is_configured_while_a_bot_token_is_saved()
    {
        using var telegram = new FakeTelegram();
        var factory = new NotificationApiFactory();
        telegram.UseIn(factory);
        await using var app = await DeliveryApp.StartAsync(factory: factory);

        var saved = await app.InScopeAsync(sp => sp.GetRequiredService<SaveTelegramSettings>()
            .HandleAsync(Admin, new SaveTelegramSettingsCommand(FakeTelegram.Token), CancellationToken.None));
        saved.IsSuccess.ShouldBeTrue();
        (await ChannelsAsync(app)).ShouldBe(
            """{"channels":[{"name":"telegram","status":"configured"},{"name":"sms","status":"not_configured"}]}""");

        await app.InScopeAsync(sp => sp.GetRequiredService<RemoveTelegramSettings>().HandleAsync(Admin, CancellationToken.None));
        (await ChannelsAsync(app)).ShouldContain("""{"name":"telegram","status":"not_configured"}""");
    }

    [Fact]
    public async Task AC42_The_api_token_is_required()
    {
        await using var app = await DeliveryApp.StartAsync();

        using var none = await app.GetWithTokenAsync("/channels", token: null);
        using var wrong = await app.GetWithTokenAsync("/channels", token: "not-the-token");

        none.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static async Task<string> ChannelsAsync(DeliveryApp app)
    {
        using var response = await app.GetAsync("/channels");
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        return text;
    }
}
