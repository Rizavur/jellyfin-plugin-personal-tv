using System.Text;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalTv.Guide;
using PersonalTv.Tuner;
using PersonalTv.Xtream;
using Xunit;

namespace PersonalTv.Tests;

public sealed class GuideTests
{
    private const string Whole = """
        <?xml version="1.0" encoding="utf-8" ?><!DOCTYPE tv SYSTEM "xmltv.dtd">
        <tv generator-info-name="x">
          <channel id="news.uk"><display-name>News</display-name></channel>
          <programme start="20261225120000 +0100" stop="20261225130000 +0100" channel="NEWS.uk"><title lang="en">Later &amp; better</title></programme>
          <programme start="20261225100000 +0000" stop="20261225110000 +0000" channel="news.uk">
            <title>A Series</title><sub-title>The Start</sub-title><desc>About it.</desc><category>News</category><category>Talk</category>
            <icon src="http://pictures/1.jpg" /><episode-num system="xmltv_ns">1.4.0/1</episode-num><previously-shown />
          </programme>
          <programme start="20261224100000 +0000" stop="20261224110000 +0000" channel="news.uk"><title>Yesterday</title></programme>
          <programme start="20261225100000 +0000" stop="20261225110000 +0000" channel="nobody.asked"><title>Other</title></programme>
          <programme start="nonsense" stop="20261225110000 +0000" channel="news.uk"><title>Broken</title></programme>
        </tv>
        """;

    private static readonly DateTimeOffset _noon = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReadsWhatIsWanted()
    {
        var guide = await Read(Whole, "news.uk");

        var programmes = Assert.Single(guide).Value;
        Assert.Equal(["A Series", "Later & better"], programmes.Select(programme => programme.Title));
        var first = programmes[0];
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), first.Start);
        Assert.Equal(("The Start", "About it.", "http://pictures/1.jpg"), (first.Episode, first.Text, first.Picture));
        Assert.Equal((2, 5), (first.Season, first.Number));
        Assert.Equal(["News", "Talk"], first.Kinds);
        Assert.True(first.IsRepeat);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 11, 0, 0, TimeSpan.Zero), programmes[1].Start);
    }

    [Fact]
    public async Task HalfAGuideIsBetterThanNone() =>
        Assert.Equal(2, (await Read(Whole[..Whole.IndexOf("<title>Yesterday", StringComparison.Ordinal)], "news.uk"))["news.uk"].Count);

    [Fact]
    public async Task APageInsteadOfAGuideIsNoGuide() =>
        Assert.Equal(
            XtreamProblem.NotAProvider,
            (await Assert.ThrowsAsync<XtreamException>(() => Read("<html><body>Welcome</body></html>", "news.uk"))).Problem);

    [Theory]
    [InlineData("20261225110000 +0100", "2026-12-25T10:00:00Z")]
    [InlineData("202612251100 -0330", "2026-12-25T14:30:00Z")]
    [InlineData("20261225110000", "2026-12-25T11:00:00Z")]
    [InlineData("tomorrow", null)]
    [InlineData(null, null)]
    public void ReadsTimes(string? text, string? time) =>
        Assert.Equal(time, GuideReader.Time(text)?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public async Task AsksOnlyOnceForAllChannels()
    {
        await using var provider = await PretendProvider.Start();
        provider.Guide = Now("news.uk");
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);
        var channels = await house.Tuner.GetChannels(false, default);

        var programmes = new List<string>();
        foreach (var channel in channels)
        {
            var found = await house.Guide.GetProgramsAsync(new ListingsProviderInfo(), channel.Id, DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddDays(2), default);
            programmes.AddRange(found.Select(programme => $"{ProviderTuner.Meaning(programme.ChannelId)!.Value.Stream} {programme.Name}"));
        }

        Assert.Equal(["11 On now"], programmes);
        Assert.Single(provider.Questions, question => question == "guide");
        Assert.Single(provider.Questions, question => question == "get_live_streams");
        Assert.Equal(login.Id, house.Logins.All[0].Id);
    }

    [Fact]
    public async Task AsksForEachChannelIfThereIsNoWholeGuide()
    {
        await using var provider = await PretendProvider.Start();
        provider.HasWholeGuide = false;
        using var house = new House("Mia");
        await house.Keeper.Save(provider.Login(), default);
        var channel = (await house.Tuner.GetChannels(false, default))[0];

        var found = await house.Guide.GetProgramsAsync(new ListingsProviderInfo(), channel.Id, DateTime.UnixEpoch, DateTime.MaxValue, default);

        Assert.Equal("The News", Assert.Single(found).Name);
    }

    [Fact]
    public async Task KeepsTheLastGuideWhenTheProviderDoesNotAnswer()
    {
        await using var provider = await PretendProvider.Start();
        provider.Guide = Now("news.uk");
        using var client = new XtreamClient();
        var clock = new Later();
        var store = new GuideStore(client, clock, NullLogger<GuideStore>.Instance);
        var login = provider.Login();
        var channels = await client.GetChannels(login, null, default);
        Assert.Single(await store.Get(login, channels[0], channels, default));

        provider.IsDown = true;
        clock.Now += TimeSpan.FromHours(4);
        Assert.Single(await store.Get(login, channels[0], channels, default));

        // Whoever changes something does not have to wait until the provider is asked again by itself.
        provider.IsDown = false;
        provider.Guide = "<tv></tv>";
        Assert.Single(await store.Get(login, channels[0], channels, default));
        store.TryAgain(login.Id);
        Assert.Empty(await store.Get(login, channels[0], channels, default));
    }

    /// <summary>Jellyfin leaves alone what has the same mark as last time, together with the tag on it.</summary>
    [Fact]
    public async Task MarksWhatIsTheSame()
    {
        var programme = (await Read(Whole, "news.uk"))["news.uk"][0];
        var words = new ListingsProviderInfo();

        var mark = ProviderGuide.Info(programme, "c", words).Etag;

        Assert.StartsWith("xmltv-sha256-v1:", mark, StringComparison.Ordinal);
        Assert.Equal(mark, ProviderGuide.Info(programme with { Kinds = [.. programme.Kinds] }, "c", words).Etag);
        Assert.NotEqual(mark, ProviderGuide.Info(programme with { Text = "Something else." }, "c", words).Etag);
    }

    private static Task<Dictionary<string, List<XtreamProgramme>>> Read(string text, params string[] channels) =>
        GuideReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)), channels, _noon, default);

    private static string Now(string channel)
    {
        var (start, end) = (DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddMinutes(50));
        return $"<tv><programme start=\"{start:yyyyMMddHHmmss} +0000\" stop=\"{end:yyyyMMddHHmmss} +0000\" channel=\"{channel}\"><title>On now</title></programme></tv>";
    }

    private sealed class Later : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
