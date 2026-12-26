using System.Globalization;
using System.Text;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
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

        var problem = await Assert.ThrowsAsync<Xtream.XtreamException>(() => house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 99), string.Empty, [], default));
        Assert.Equal(404, problem.Status);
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

        var viewers = open.ConvertAll(live => ((IDirectStreamProvider)live).GetStream());
        await Assert.ThrowsAsync<LiveTvConflictException>(() => house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 12), string.Empty, open, default));
        // Somebody else's login has connections of its own.
        open.Add(await house.Tuner.GetChannelStream(ProviderTuner.IdOf(other.Id, 12), string.Empty, open, default));

        // One stops watching, but Jellyfin never hears of it.
        await viewers[0].DisposeAsync();
        open.Add(await house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 12), string.Empty, open, default));
        Assert.False(open[0].EnableStreamSharing);
        Assert.True(open[^1].EnableStreamSharing);
        Assert.All(open[1..^1], live => Assert.True(live.EnableStreamSharing));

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

    /// <summary>An app that crashes does not say goodbye, and the provider may allow only one channel.</summary>
    [Fact]
    public async Task GivesTheConnectionBackWhenNobodyWatchesAnyMore()
    {
        await using var provider = await PretendProvider.Start();
        using var client = new Xtream.XtreamClient();
        using var line = new Line();
        using var live = new ChannelStream(
            client, provider.Login(), 11, line, new() { Id = "11" }, string.Empty, new ChannelMemory(), NullLogger.Instance, TimeSpan.FromSeconds(1));
        await live.Open(default);
        var viewer = live.GetStream();

        // Somebody who paused still watches.
        await Task.Delay(1500);
        Assert.True(live.EnableStreamSharing);
        Assert.Equal(1, provider.Watching);

        await viewer.DisposeAsync();
        Assert.True(await Until(() => provider.Watching == 0 && line.IsFree));
        Assert.False(live.EnableStreamSharing);
        await live.Close();
    }

    private sealed class Line : IDisposable
    {
        public bool IsFree { get; private set; }

        public void Dispose() => IsFree = true;
    }

    [Fact]
    public async Task SomebodyNewGetsTheLastSecondsAtOnce()
    {
        var buffer = new LiveBuffer { HeadStart = TimeSpan.FromSeconds(1) };
        Write(buffer, 0, 50);
        Assert.Equal(0, (await Numbers(buffer.NewReader(), 1))[0]);

        await Task.Delay(1200);
        Write(buffer, 50, 50);

        Assert.Equal(50, (await Numbers(buffer.NewReader(), 1))[0]);
    }

    /// <summary>Jellyfin waits for three seconds and starts a program, unless it is told what is in a channel.</summary>
    [Fact]
    public async Task SaysWhatIsInAChannelSoThatItStartsAtOnce()
    {
        await using var provider = await PretendProvider.Start();
        provider.Video = await File.ReadAllBytesAsync("channels/aac.ts");
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);

        using var live = await house.Tuner.GetChannelStream(ProviderTuner.IdOf(login.Id, 11), string.Empty, [], default);

        Assert.False(live.MediaSource.SupportsProbing);
        Assert.Equal(["h264", "aac"], live.MediaSource.MediaStreams.Select(stream => stream.Codec));
        await live.Close();
    }

    /// <summary>Some channels send a whole picture only every ten seconds, and without one nobody knows its size.</summary>
    [Fact]
    public async Task DoesNotWaitForTheFirstWholePicture()
    {
        await using var provider = await PretendProvider.Start();
        var whole = await File.ReadAllBytesAsync("channels/aac.ts");
        provider.Video = Replaced(whole, [0, 0, 1, 0x67], [0, 0, 1, 0x6C]);
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);
        var channel = ProviderTuner.IdOf(login.Id, 11);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var first = await house.Tuner.GetChannelStream(channel, string.Empty, [], default);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.9, 2.5);
        Assert.False(first.MediaSource.SupportsProbing);
        Assert.Equal(["h264", "aac"], first.MediaSource.MediaStreams.Select(stream => stream.Codec));
        Assert.Null(first.MediaSource.MediaStreams[0].Width);

        // It comes after all, and is known the next time.
        provider.Video = whole;
        await Task.Delay(1000);
        await first.Close();
        provider.Video = Replaced(whole, [0, 0, 1, 0x67], [0, 0, 1, 0x6C]);
        clock.Restart();
        using var second = await house.Tuner.GetChannelStream(channel, string.Empty, [], default);
        Assert.Equal(320, second.MediaSource.MediaStreams[0].Width);
        await second.Close();
    }

    private static byte[] Replaced(byte[] video, byte[] old, byte[] now)
    {
        var copy = video.ToArray();
        for (var at = 0; copy.AsSpan(at).IndexOf(old) is var next and >= 0; at += next + 1)
        {
            now.CopyTo(copy, at + next);
        }

        return copy;
    }

    [Fact]
    public async Task RemembersWhatJellyfinHadToFindOut()
    {
        await using var provider = await PretendProvider.Start();
        provider.Video = await File.ReadAllBytesAsync("channels/mpeg2.ts");
        using var house = new House("Mia");
        var login = await house.Keeper.Save(provider.Login(), default);
        var channel = ProviderTuner.IdOf(login.Id, 11);

        using var first = await house.Tuner.GetChannelStream(channel, string.Empty, [], default);
        Assert.True(first.MediaSource.SupportsProbing);
        first.MediaSource.MediaStreams = [new MediaStream { Type = MediaStreamType.Video, Codec = "mpeg2video", Index = -1 }];
        await first.Close();
        using var second = await house.Tuner.GetChannelStream(channel, string.Empty, [], default);
        await second.Close();
        // It shows something else now, so what was known about it is of no use.
        provider.Video = Replaced(provider.Video, [0x02, 0xE1, 0x00], [0x10, 0xE1, 0x00]);
        using var third = await house.Tuner.GetChannelStream(channel, string.Empty, [], default);
        await third.Close();

        Assert.False(second.MediaSource.SupportsProbing);
        Assert.Equal("mpeg2video", second.MediaSource.MediaStreams[0].Codec);
        Assert.True(third.MediaSource.SupportsProbing);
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
