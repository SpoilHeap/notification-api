using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NotificationApi.Application.Settings;

namespace NotificationApi.Web.Tests.Components;

/// <summary>The retention setting on the Settings page (AC72, AC82, AC83).</summary>
public sealed class RetentionSettingsPageTests
{
    [Fact]
    public async Task AC72_Retention_shows_30_days_by_default()
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);

        var html = await ui.GetAsync("/settings");

        html.ShouldContain("<h2>Retention</h2>");
        html.ShouldContain("name=\"Retention.Days\" value=\"30\" type=\"number\" inputmode=\"numeric\" min=\"1\" max=\"365\"");
        html.ShouldContain("From 1 to 365 days. The default is 30.");
    }

    [Fact]
    public async Task AC72_Retention_can_be_changed_and_is_audited()
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);

        using (var response = await ui.PostAsync("/settings", "save-retention", [KeyValuePair.Create("Retention.Days", "90")]))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
            response.Headers.Location!.OriginalString.ShouldBe("/settings?saved=retention");
        }

        var page = await ui.GetAsync("/settings?saved=retention");
        page.ShouldContain("Retention saved.");
        page.ShouldContain("name=\"Retention.Days\" value=\"90\"");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<GetRetentionSettings>().HandleAsync(TestContext.Current.CancellationToken)).Days.ShouldBe(90);
        }

        AuditLogPageTests.AuditRows(await ui.GetAsync("/audit")).ShouldBe(["Alice | Update | Settings retention | Retention changed from 30 days to 90 days"]);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("366")]
    [InlineData("abc")]
    [InlineData("")]
    public async Task AC72_Values_outside_1_to_365_get_a_field_error(string typed)
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);

        var html = await ui.SubmitInvalidAsync("/settings", "save-retention", ("Retention.Days", typed));

        html.ShouldContain("data-testid=\"error-retention_days\"");
        html.ShouldContain("Enter a whole number of days from 1 to 365.");
        html.ShouldContain($"name=\"Retention.Days\" value=\"{typed}\"");
        (await ui.GetAsync("/settings")).ShouldContain("name=\"Retention.Days\" value=\"30\"");
        (await ui.GetAsync("/audit")).ShouldContain("data-testid=\"empty\"");
    }

    [Fact]
    public async Task AC83_Saving_retention_without_an_antiforgery_token_is_rejected()
    {
        await using var factory = new NotificationApiFactory();
        using var ui = UiClient.For(factory);

        using var response = await ui.PostAsync("/settings", "save-retention", [KeyValuePair.Create("Retention.Days", "1")], antiforgery: false);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ui.GetAsync("/settings")).ShouldContain("name=\"Retention.Days\" value=\"30\"");
    }
}
