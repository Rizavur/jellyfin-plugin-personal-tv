using System.Globalization;
using System.Text;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using Xunit;

namespace PersonalTv.Tests;

public sealed class TunerTests
{
    [Fact]
    public async Task ShowsOnlyChosenChannelsUnderTheirNewNames()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = provider.Login() with
        {
            Choice = new ChannelChoice
            {
                Groups = new Dictionary<string, IReadOnlyList<int>> { ["1"] = [12], ["2"] = [] },
                Changes = new Dictionary<int, ChannelChange> { [12] = new("Sports", 7) },
            },
        };
        await house.Keeper.Save(login, default);

        var channels = await house.Tuner.GetChannels(false, default);

        Assert.Equal([("Kids One", "3"), ("Sports", "7")], channels.OrderBy(channel => channel.Name).Select(channel => (channel.Name, channel.Number)));
        Assert.Contains("Kids", channels.Single(channel => channel.Name == "Kids One").Tags);
    }

    /// <summary>Otherwise an hour without the provider would cost everybody their favourites.</summary>
    [Fact]
    public async Task KeepsTheChannelsWhenTheProviderDoesNotAnswer()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        await house.Keeper.Save(provider.Login(), default);
        await house.Tuner.GetChannels(false, default);

        provider.IsDown = true;
        Assert.Equal(3, (await house.Tuner.GetChannels(false, default)).Count);
        provider.IsDown = false;
        provider.Channels = "[]";
        Assert.Equal(3, (await house.Tuner.GetChannels(false, default)).Count);
    }

    [Fact]
    public async Task OneBrokenLoginDoesNotTakeTheOthersWithIt()
    {
        await using var good = await PretendProvider.Start();
        await using var bad = await PretendProvider.Start();
        using var house = new House("Mia");
        await house.Keeper.Save(bad.Login(), default);
        await house.Keeper.Save(good.Login(), default);
        bad.IsDown = true;

        Assert.Equal(3, (await house.Tuner.GetChannels(false, default)).Count);
    }

    [Fact]
    public async Task TwoPeopleWatchOverOneConnection()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);

        using var live = await house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 11), string.Empty, [], default);
        await using var one = ((IDirectStreamProvider)live).GetStream();
        await using var two = ((IDirectStreamProvider)live).GetStream();

        Assert.True((await Numbers(one, 500)).SequenceEqual(Enumerable.Range(0, 500)));
        Assert.True((await Numbers(two, 500)).SequenceEqual(Enumerable.Range(0, 500)));
        Assert.Equal(1, provider.Watching);
        Assert.DoesNotContain(PretendProvider.UserName, live.MediaSource.Path);
        Assert.DoesNotContain(provider.Address.Authority, live.MediaSource.Path);

        await live.Close();
        Assert.True(await Until(() => provider.Watching == 0));
    }

    [Fact]
    public async Task GoesOnAfterTheProviderHangsUp()
    {
        await using var provider = await PretendProvider.Start();
        provider.PacketsUntilHangUp = 2000;
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);

        using var live = await house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 11), string.Empty, [], default);
        await using var viewer = ((IDirectStreamProvider)live).GetStream();

        Assert.True((await Numbers(viewer, 3000)).SequenceEqual(Enumerable.Range(0, 2000).Concat(Enumerable.Range(0, 1000))));
        await live.Close();
    }

    [Fact]
    public async Task SaysAtOnceIfAChannelDoesNotOpen()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);

        await Assert.ThrowsAsync<Xtream.XtreamException>(() => house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 99), string.Empty, [], default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => house.Tuner.GetChannelStream("m3u_1", string.Empty, [], default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => house.Tuner.GetChannelStream(ProviderTuner.IdOf(Guid.NewGuid(), 11), string.Empty, [], default));
    }

    [Fact]
    public async Task DoesNotOpenMoreThanTheLoginAllows()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);
        var other = await house.Keeper.Save(provider.Login(), default);
        var open = new List<ILiveStream>();
        for (var number = 0; number < login.Connections; number++)
        {
            open.Add(await house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 11), string.Empty, open, default));
        }

        await Assert.ThrowsAsync<LiveTvConflictException>(() => house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 12), string.Empty, open, default));
        // Somebody else's login has connections of its own.
        open.Add(await house.Tuner.GetChannelStream(ProviderTuner.IdOf(other.Id, 12), string.Empty, open, default));

        foreach (var live in open)
        {
            await live.Close();
        }
    }

    [Fact]
    public async Task WhoeverIsTooSlowGoesOnWithANewerMoment()
    {
        var buffer = new LiveBuffer(size: LiveBuffer.Packet * 100, headStart: LiveBuffer.Packet * 10);
        Write(buffer, 0, 5);
        await using var viewer = buffer.NewReader();
        Assert.Equal([0, 1, 2, 3, 4], await Numbers(viewer, 5));

        Write(buffer, 5, 1000);

        var numbers = await Numbers(viewer, 10);
        Assert.InRange(numbers[0], 990, 996);
        Assert.Equal(Enumerable.Range(numbers[0], 10), numbers);
    }

    [Fact]
    public async Task BeginsWithAWholePacketAndEndsWhenTheChannelDoes()
    {
        var buffer = new LiveBuffer(size: LiveBuffer.Packet * 100, headStart: (LiveBuffer.Packet * 10) + 50);
        Write(buffer, 0, 50);
        await using var viewer = buffer.NewReader();
        buffer.End();

        Assert.Equal(Enumerable.Range(40, 10), await Numbers(viewer, 10));
        Assert.Equal(0, await viewer.ReadAsync(new byte[10]));
    }

    private static void Write(LiveBuffer buffer, int first, int count)
    {
        for (var number = first; number < first + count; number++)
        {
            buffer.Write(PretendProvider.Packet(number));
        }
    }

    /// <summary>Reads packets, and says which ones they were.</summary>
    private static async Task<List<int>> Numbers(Stream viewer, int count)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var numbers = new List<int>();
        var packet = new byte[LiveBuffer.Packet];
        for (var number = 0; number < count; number++)
        {
            await viewer.ReadExactlyAsync(packet, limit.Token);
            Assert.Equal(0x47, packet[0]);
            numbers.Add(int.Parse(Encoding.ASCII.GetString(packet, 1, 8), CultureInfo.InvariantCulture));
        }

        return numbers;
    }

    private static async Task<bool> Until(Func<bool> isSo)
    {
        for (var tries = 0; tries < 100 && !isSo(); tries++)
        {
            await Task.Delay(50);
        }

        return isSo();
    }
}
