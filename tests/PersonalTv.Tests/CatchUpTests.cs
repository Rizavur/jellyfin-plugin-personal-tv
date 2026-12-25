using System.Globalization;
using MediaBrowser.Controller.Channels;
using PersonalTv.Access;
using PersonalTv.Logins;
using Xunit;

namespace PersonalTv.Tests;

public sealed class CatchUpTests
{
    [Fact]
    public async Task ShowsWhatWasOnByChannelAndDay()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia", "Ben");
        var login = provider.Login(house.Person("Mia").Id) with { ShowsCatchUp = true };
        await house.Keeper.Save(login, default);

        var channel = Assert.Single(await Open(house, null));
        var day = Assert.Single(await Open(house, channel.Id));
        var programme = Assert.Single(await Open(house, day.Id));

        Assert.Equal("UK: News", channel.Name);
        Assert.Equal("2026-12-25 Friday", day.Name);
        Assert.EndsWith("The News", programme.Name, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromHours(1).Ticks, programme.RunTimeTicks);
        Assert.Contains("/timeshift/60/2026-12-25:13-00/11.ts?seal=", Assert.Single(programme.MediaSources).Path, StringComparison.Ordinal);
        Assert.All([channel, day, programme], item => Assert.Equal([AccessTags.Of(login.Id)], item.Tags));
        Assert.True(house.CatchUp.IsEnabledFor(house.Person("Mia").Id.ToString("N", CultureInfo.InvariantCulture)));
        Assert.False(house.CatchUp.IsEnabledFor(house.Person("Ben").Id.ToString("N", CultureInfo.InvariantCulture)));
        Assert.Equal(1, house.CatchUpUpdates);
    }

    [Fact]
    public async Task NothingThatIsStillOnOrTooLongAgo()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        await house.Keeper.Save(provider.Login() with { ShowsCatchUp = true }, default);
        var channel = Assert.Single(await Open(house, null));

        house.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(1798203000);
        Assert.Empty(await Open(house, channel.Id));
        house.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(1798203600).AddDays(8);
        Assert.Empty(await Open(house, channel.Id));
    }

    [Fact]
    public async Task NothingUnlessItIsTurnedOn()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        await house.Keeper.Save(provider.Login(house.Person("Mia").Id), default);

        Assert.Empty(await Open(house, null));
        Assert.False(house.CatchUp.IsEnabledFor(house.Person("Mia").Id.ToString("N", CultureInfo.InvariantCulture)));
        Assert.Equal(0, house.CatchUpUpdates);
    }

    private static async Task<IReadOnlyList<ChannelItemInfo>> Open(House house, string? folder) =>
        (await house.CatchUp.GetChannelItems(new InternalChannelItemQuery { FolderId = folder }, default)).Items;
}
