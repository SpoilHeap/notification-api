using NotificationApi.Application.Telegram;

namespace NotificationApi.Application.Tests.Telegram;

public sealed class TelegramBotChangesTests
{
    [Fact]
    public async Task Notify_completes_the_pending_change_and_starts_a_new_one()
    {
        var changes = new TelegramBotChanges();
        var first = changes.NextChange;
        first.IsCompleted.ShouldBeFalse();

        changes.Notify();

        await first.WaitAsync(TestContext.Current.CancellationToken);
        changes.NextChange.IsCompleted.ShouldBeFalse();
        changes.NextChange.ShouldNotBeSameAs(first);
    }
}
