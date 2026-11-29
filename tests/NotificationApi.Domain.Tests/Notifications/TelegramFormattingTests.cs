using System.Net;
using System.Text;
using NotificationApi.Domain.Notifications;

namespace NotificationApi.Domain.Tests.Notifications;

/// <summary>
/// Spec §6 "Long messages": Telegram allows 4096 characters counted after HTML parsing. A longer text has its message
/// cut, on the unescaped text, to exactly 4096 characters including a trailing ellipsis, never inside an escape and
/// never splitting a surrogate pair.
/// </summary>
public sealed class TelegramFormattingTests
{
    private const int Max = MessageFormatter.TelegramMaxLength;
    private const string Emoji = "\U0001F600"; // 😀, a surrogate pair

    [Fact]
    public void The_limit_is_telegrams_4096_and_the_ellipsis_is_one_character()
    {
        Max.ShouldBe(4096);
        MessageFormatter.Ellipsis.ShouldBe('…');
    }

    [Theory]
    [InlineData(Max - 1)]
    [InlineData(Max)]
    public void A_message_that_fits_is_not_cut(int length)
    {
        var message = new string('a', length);

        MessageFormatter.Telegram(null, message).ShouldBe(message);
    }

    [Theory]
    [InlineData(Max + 1)]
    [InlineData(Max + 2)]
    [InlineData(10_000)]
    public void A_longer_message_is_cut_to_exactly_4096_with_an_ellipsis(int length)
    {
        var text = MessageFormatter.Telegram(null, new string('a', length));

        text.Length.ShouldBe(Max);
        text.ShouldBe(new string('a', Max - 1) + "…");
    }

    [Fact]
    public void With_a_title_the_title_and_newline_count_and_the_tags_do_not()
    {
        var title = new string('T', 200);
        var fits = new string('m', Max - 201);

        MessageFormatter.Telegram(title, fits).ShouldBe($"<b>{title}</b>\n{fits}");

        var text = MessageFormatter.Telegram(title, fits + "m");
        text.ShouldBe($"<b>{title}</b>\n{new string('m', Max - 202)}…");
        Parsed(text).Length.ShouldBe(Max);
    }

    [Fact]
    public void The_largest_request_the_api_accepts_is_cut_in_the_message_only()
    {
        // /notify allows a 200-character title and a 4000-character message: 4201 after parsing.
        var title = new string('T', 200);
        var message = new string('m', 4000);

        var text = MessageFormatter.Telegram(title, message);

        text.ShouldStartWith($"<b>{title}</b>\n");
        Parsed(text).Length.ShouldBe(Max);
        Parsed(text).ShouldBe($"{title}\n{message[..(Max - 202)]}…");
    }

    [Fact]
    public void Escapes_count_as_one_character_so_an_escaped_text_that_fits_is_not_cut()
    {
        var message = new string('&', Max);

        var text = MessageFormatter.Telegram(null, message);

        text.ShouldBe(string.Concat(Enumerable.Repeat("&amp;", Max)));
        Parsed(text).ShouldBe(message);
    }

    [Fact]
    public void An_escaped_text_that_is_too_long_is_cut_between_escapes()
    {
        var text = MessageFormatter.Telegram(null, new string('<', Max + 1));

        text.ShouldBe(string.Concat(Enumerable.Repeat("&lt;", Max - 1)) + "…");
        Parsed(text).Length.ShouldBe(Max);
    }

    [Theory]
    [InlineData("<", "&lt;")]
    [InlineData(">", "&gt;")]
    [InlineData("&", "&amp;")]
    [InlineData("\"", "&quot;")]
    [InlineData("'", "&#39;")]
    public void A_special_character_just_before_the_cut_is_kept_whole(string special, string escaped)
    {
        var message = new string('a', Max - 2) + special + "tail";

        var text = MessageFormatter.Telegram(null, message);

        text.ShouldBe(new string('a', Max - 2) + escaped + "…");
        Parsed(text).Length.ShouldBe(Max);
    }

    [Theory]
    [InlineData("<")]
    [InlineData("&")]
    public void A_special_character_just_after_the_cut_is_dropped_whole(string special)
    {
        var message = new string('a', Max - 1) + special + "tail";

        var text = MessageFormatter.Telegram(null, message);

        text.ShouldBe(new string('a', Max - 1) + "…");
    }

    [Fact]
    public void A_surrogate_pair_across_the_cut_is_dropped_whole_leaving_one_character_less()
    {
        var message = new string('a', Max - 2) + Emoji + "tail"; // the pair is at Max-2 and Max-1; the cut is at Max-1

        var text = MessageFormatter.Telegram(null, message);

        text.ShouldBe(new string('a', Max - 2) + "…");
        text.Length.ShouldBe(Max - 1);
        HasLoneSurrogate(text).ShouldBeFalse();
    }

    [Fact]
    public void A_surrogate_pair_just_before_the_cut_is_kept()
    {
        var message = new string('a', Max - 3) + Emoji + "tail";

        var text = MessageFormatter.Telegram(null, message);

        text.ShouldBe(new string('a', Max - 3) + Emoji + "…");
        text.Length.ShouldBe(Max);
    }

    [Fact]
    public void A_message_of_emoji_is_cut_between_pairs()
    {
        var message = string.Concat(Enumerable.Repeat(Emoji, Max)); // 8192 code units

        var text = MessageFormatter.Telegram(null, message);

        text.Length.ShouldBe(Max - 1); // 2047 pairs and the ellipsis
        text.ShouldEndWith(Emoji + "…");
        HasLoneSurrogate(text).ShouldBeFalse();
    }

    [Fact]
    public void A_title_that_leaves_room_for_only_the_ellipsis_keeps_the_ellipsis_as_the_message()
    {
        var title = new string('T', Max - 2);

        MessageFormatter.Telegram(title, "hello").ShouldBe($"<b>{title}</b>\n…");
        MessageFormatter.Telegram(title, "h").ShouldBe($"<b>{title}</b>\nh");
    }

    [Theory]
    [InlineData(Max - 1)]
    [InlineData(Max)]
    public void A_title_that_fits_but_leaves_no_room_for_the_message_is_kept_whole_and_the_message_dropped(int titleLength)
    {
        var title = new string('T', titleLength);

        MessageFormatter.Telegram(title, "hello").ShouldBe($"<b>{title}</b>", "the title fits: no ellipsis");
    }

    [Fact]
    public void A_title_that_leaves_exactly_room_for_the_newline_keeps_an_empty_message()
    {
        var title = new string('T', Max - 1); // the message budget is 0

        var text = MessageFormatter.Telegram(title, string.Empty);

        text.ShouldBe($"<b>{title}</b>\n");
        Parsed(text).Length.ShouldBe(Max);
    }

    [Theory]
    [InlineData(Max + 1)]
    [InlineData(Max + 500)]
    public void A_title_too_long_for_any_message_is_cut_and_the_message_dropped(int titleLength)
    {
        var title = new string('T', titleLength);

        var text = MessageFormatter.Telegram(title, "hello");

        text.ShouldBe($"<b>{new string('T', Max - 1)}…</b>");
        Parsed(text).Length.ShouldBe(Max);
    }

    [Fact]
    public void Title_escapes_are_counted_unescaped_too()
    {
        var title = new string('&', 200);

        var text = MessageFormatter.Telegram(title, new string('m', 4000));

        Parsed(text).Length.ShouldBe(Max);
        text.ShouldStartWith("<b>" + string.Concat(Enumerable.Repeat("&amp;", 200)) + "</b>\n");
    }

    [Fact]
    public void Non_ascii_text_is_not_escaped()
    {
        MessageFormatter.Telegram("Café", "Größe: 5 € — ok " + Emoji).ShouldBe("<b>Café</b>\nGröße: 5 € — ok " + Emoji);
    }

    [Fact]
    public void Render_cuts_telegram_but_never_sms()
    {
        var message = new string('m', 5000);

        MessageFormatter.Render(ChannelType.Telegram, null, message).Length.ShouldBe(Max);
        MessageFormatter.Render(ChannelType.Sms, "Title", message).Length.ShouldBe(5007);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Any_mix_of_text_parses_back_to_a_prefix_of_the_original_within_the_limit(int seed)
    {
        var random = new Random(seed);
        string[] pieces = ["a", "<", ">", "&", "\"", "'", "é", Emoji, " ", "\n", "&lt;", "<b>"];
        var title = random.Next(3) == 0 ? null : Build(random, pieces, random.Next(0, 250));
        var message = Build(random, pieces, random.Next(3000, 6000));
        var original = string.IsNullOrEmpty(title) ? message : $"{title}\n{message}";

        var text = MessageFormatter.Telegram(title, message);
        var parsed = Parsed(text);

        parsed.Length.ShouldBeLessThanOrEqualTo(Max);
        HasLoneSurrogate(parsed).ShouldBeFalse();
        if (original.Length <= Max)
        {
            parsed.ShouldBe(original);
        }
        else
        {
            parsed.Length.ShouldBeGreaterThanOrEqualTo(Max - 1);
            parsed.ShouldEndWith("…");
            original.ShouldStartWith(parsed[..^1]);
        }
    }

    /// <summary>The text as Telegram counts it: our only tags are the title's <c>&lt;b&gt;</c>; everything else is escaped.</summary>
    private static string Parsed(string html) =>
        WebUtility.HtmlDecode(html.Replace("<b>", string.Empty, StringComparison.Ordinal).Replace("</b>", string.Empty, StringComparison.Ordinal));

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && (i + 1 == text.Length || !char.IsLowSurrogate(text[i + 1])))
            {
                return true;
            }

            if (char.IsLowSurrogate(text[i]) && (i == 0 || !char.IsHighSurrogate(text[i - 1])))
            {
                return true;
            }
        }

        return false;
    }

    private static string Build(Random random, string[] pieces, int length)
    {
        var builder = new StringBuilder();
        while (builder.Length < length)
        {
            builder.Append(pieces[random.Next(pieces.Length)]);
        }

        return builder.ToString();
    }
}
