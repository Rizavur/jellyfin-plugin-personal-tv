using System.Collections.Concurrent;
using Jellyfin.Data;
using Jellyfin.Data.Events;
using Jellyfin.Data.Events.Users;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalTv.Access;
using PersonalTv.Library;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using Xunit;

namespace PersonalTv.Tests;

/// <summary>The one thing that must never go wrong: nobody sees somebody else's television.</summary>
public sealed class AccessTests
{
    private static TvLogin Login(params Guid[] viewers) =>
        new(Guid.NewGuid(), "TV", new Uri("http://example.com/"), "u", "p") { Viewers = viewers };

    private static readonly string[] _horror = ["horror"];

    [Fact]
    public async Task EachPersonSeesOnlyTheirOwnChannels()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia", "Ben");
        var (mia, ben) = (house.Person("Mia"), house.Person("Ben"));
        await house.Keeper.Save(provider.Login(mia.Id), default);
        await house.Keeper.Save(provider.Login(ben.Id), default);

        var channels = await house.Tuner.GetChannels(false, default);

        Assert.Equal(6, channels.Count);
        Assert.Equal(3, Visible(mia));
        Assert.Equal(3, Visible(ben));
        Assert.DoesNotContain(channels, channel => IsVisible(channel, mia) && IsVisible(channel, ben));

        int Visible(User user) => channels.Count(channel => IsVisible(channel, user));
    }

    [Fact]
    public async Task AFamilyCanShareALogin()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia", "Ben", "Guest");
        await house.Keeper.Save(provider.Login(house.Person("Mia").Id, house.Person("Ben").Id), default);

        var channel = (await house.Tuner.GetChannels(false, default))[0];

        Assert.True(IsVisible(channel, house.Person("Mia")));
        Assert.True(IsVisible(channel, house.Person("Ben")));
        Assert.False(IsVisible(channel, house.Person("Guest")));
    }

    [Fact]
    public async Task IsHiddenBeforeItIsThere()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia", "Ben");
        house.UserEvents.On("UpdateUserAsync", _ =>
        {
            // The tuner shows what is in here.
            Assert.Empty(house.Logins.All);
            return Task.CompletedTask;
        });

        await house.Keeper.Save(provider.Login(house.Person("Mia").Id), default);

        Assert.Single(house.Logins.All);
        Assert.Single(House.HiddenFrom(house.Person("Ben")));
    }

    [Fact]
    public async Task SomebodyNewSeesNothingOfTheOthers()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        await house.Keeper.Save(provider.Login(house.Person("Mia").Id), default);

        var guest = house.Add("Guest");
        await new NewAccounts(house.Access, house.Logins).OnEvent(new UserCreatedEventArgs(guest));

        Assert.False(IsVisible((await house.Tuner.GetChannels(true, default))[0], guest));
    }

    [Fact]
    public async Task ComesBackAfterAnOldPageOverwroteTheAccount()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia", "Ben");
        var ben = house.Person("Ben");
        await house.Access.StartAsync(default);
        await house.Keeper.Save(provider.Login(house.Person("Mia").Id), default);

        ben.SetPreference(PreferenceKind.BlockedTags, _horror);
        house.UserEvents.Raise("OnUserUpdated", new GenericEventArgs<User>(ben));

        Assert.Equal(["horror", AccessTags.Of(house.Logins.All[0].Id)], House.HiddenFrom(ben));
        await house.Access.StopAsync(default);
    }

    [Fact]
    public void LeavesOtherTagsAlone()
    {
        var (me, other) = (Guid.NewGuid(), Guid.NewGuid());
        var (mine, theirs) = (Login(me), Login(other));

        Assert.Equal(["horror", AccessTags.Of(theirs.Id)], AccessTags.Hidden(me, ["horror"], [mine, theirs], [])!);
        Assert.Equal(["horror"], AccessTags.Hidden(me, ["horror", AccessTags.Of(theirs.Id)], [mine], [])!);
    }

    [Fact]
    public void WritesNothingIfEverythingIsRight()
    {
        var (me, other) = (Guid.NewGuid(), Guid.NewGuid());
        var (one, two) = (Login(other), Login(other));

        Assert.Null(AccessTags.Hidden(me, ["horror"], [Login(me)], []));
        Assert.Null(AccessTags.Hidden(me, [AccessTags.Of(two.Id), "horror", AccessTags.Of(one.Id)], [one, two], []));
    }

    /// <summary>Jellyfin takes the channels away only with its next update, and the server can be restarted before.</summary>
    [Fact]
    public async Task ARemovedLoginIsHiddenUntilNothingOfItIsLeft()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia");
        var mia = house.Person("Mia");
        var login = await house.Keeper.Save(provider.Login(mia.Id), default);
        house.Library.Add(new Movie { Tags = [AccessTags.Of(login.Id)] });

        await house.Keeper.Remove(login.Id, default);
        Assert.Equal([AccessTags.Of(login.Id)], House.HiddenFrom(mia));
        await house.Access.StartAsync(default);
        Assert.Equal([AccessTags.Of(login.Id)], House.HiddenFrom(mia));

        house.Library.Clear();
        await house.Access.StartAsync(default);
        Assert.Empty(House.HiddenFrom(mia));
    }

    [Fact]
    public async Task ChangingWhoMayWatchWorksAtOnce()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House("Mia", "Ben");
        var (mia, ben) = (house.Person("Mia"), house.Person("Ben"));
        var login = await house.Keeper.Save(provider.Login(mia.Id), default);
        var updates = house.GuideUpdates;

        await house.Keeper.Save(login with { Viewers = [ben.Id] }, default);

        var channel = (await house.Tuner.GetChannels(true, default))[0];
        Assert.False(IsVisible(channel, mia));
        Assert.True(IsVisible(channel, ben));
        // The channels are the same, so nobody has to wait for them again.
        Assert.Equal(updates, house.GuideUpdates);
    }

    /// <summary>"On now" does not look at the channel, so the programmes need the tag themselves.</summary>
    [Fact]
    public async Task TagsProgrammesRightAfterJellyfinWroteThem()
    {
        var login = Guid.NewGuid();
        var channel = new LiveTvChannel { Id = Guid.NewGuid(), ExternalId = ProviderTuner.IdOf(login, 11) };
        var other = new LiveTvChannel { Id = Guid.NewGuid(), ExternalId = "m3u_1" };
        var left = Programme(channel);
        var foreign = Programme(other);
        var programmes = new ConcurrentQueue<LiveTvProgram>([left, foreign]);
        var saved = new ConcurrentQueue<BaseItem>();
        var failures = 0;
        var (library, settings) = Pretend<ILibraryManager>.New();
        settings
            .On("GetItemList", asked =>
            {
                var query = (InternalItemsQuery)asked[0]!;
                return query.ChannelIds.Count == 0
                    ? new List<BaseItem> { channel, other }.Where(item => query.ExternalId is null || item.ExternalId == query.ExternalId).ToList()
                    // The database only knows what was saved.
                    : programmes.Where(item => query.ChannelIds.Contains(item.ChannelId) && !saved.Contains(item)).ToList<BaseItem>();
            })
            .On("UpdateItemsAsync", asked =>
            {
                if (failures++ == 0)
                {
                    throw new InvalidOperationException("The database is busy");
                }

                foreach (var item in (IReadOnlyList<BaseItem>)asked[0]!)
                {
                    saved.Enqueue(item);
                }

                return Task.CompletedTask;
            });
        using var tagger = new GuideTagger(library, new Hurry(), NullLogger<GuideTagger>.Instance);
        var step = new ChannelStep(tagger);

        // The one that was left over from last time, and after a first try that failed.
        await tagger.StartAsync(default);
        await Until(() => saved.Contains(left));

        // While Jellyfin is still busy with the channel.
        tagger.Follow(channel.ExternalId);
        var early = Programme(channel);
        programmes.Enqueue(early);
        await Until(() => saved.Contains(early));

        // When it is done.
        var late = Programme(channel);
        programmes.Enqueue(late);
        Assert.True(step.HasChanged(channel, null!));
        Assert.False(step.HasChanged(other, null!));
        await step.FetchAsync(channel, null!, default);

        Assert.Contains(late, saved);
        Assert.All([left, early, late], item => Assert.Equal(["News", AccessTags.Of(login)], item.Tags));
        Assert.Equal(["News"], foreign.Tags);

        static LiveTvProgram Programme(LiveTvChannel channel) => new() { Id = Guid.NewGuid(), ChannelId = channel.Id, Tags = ["News"] };
    }

    /// <summary>On a busy server, Jellyfin can write a title down before it knows that its library is hidden.</summary>
    [Fact]
    public async Task HidesTitlesThatJellyfinForgotToHide()
    {
        var (mine, folder) = (Guid.NewGuid(), Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var places = new ShelfPlaces(folder);
        Directory.CreateDirectory(places.Of(mine, Xtream.TitleKind.Film));
        Movie Film(string path) => new() { Id = Guid.NewGuid(), Path = path, Tags = ["Comedy"] };
        var left = Film(Path.Combine(places.Of(mine, Xtream.TitleKind.Film), "Left", "Left.strm"));
        var late = Film(Path.Combine(places.Of(mine, Xtream.TitleKind.Film), "Late", "Late.strm"));
        var other = Film("/films/Other.mkv");
        var asked = new ConcurrentQueue<Guid>();
        var failures = 0;
        var (library, settings) = Pretend<ILibraryManager>.New();
        settings
            .On("FindByPath", _ => new Folder { Id = Guid.NewGuid() })
            .On("GetItemList", question =>
            {
                var query = (InternalItemsQuery)question[0]!;
                Array.ForEach(query.ItemIds, asked.Enqueue);
                var found = query.ItemIds.Length == 0 ? [left] : new[] { left, late, other }.Where(film => query.ItemIds.Contains(film.Id));
                return found.Where(film => !query.ExcludeInheritedTags.Intersect(film.Tags).Any()).ToList<BaseItem>();
            })
            .On("UpdateItemsAsync", _ => failures++ == 1 ? throw new InvalidOperationException("The database is busy") : Task.CompletedTask);
        using var guard = new TitleGuard(library, places, new Hurry(), NullLogger<TitleGuard>.Instance);

        await guard.StartAsync(default);
        await Until(() => left.Tags.Length == 2);
        settings.Raise("ItemAdded", new ItemChangeEventArgs { Item = late });
        settings.Raise("ItemAdded", new ItemChangeEventArgs { Item = other });
        await Until(() => late.Tags.Length == 2);
        await guard.StopAsync(default);
        Directory.Delete(folder, recursive: true);

        Assert.Equal(["Comedy", AccessTags.Of(mine)], late.Tags);
        Assert.Equal(["Comedy"], other.Tags);
        Assert.DoesNotContain(other.Id, asked);
    }

    private static async Task Until(Func<bool> isSo)
    {
        for (var tries = 0; tries < 200 && !isSo(); tries++)
        {
            await Task.Delay(20);
        }

        Assert.True(isSo());
    }

    [Theory]
    [InlineData("personal-tv_0123456789abcdef0123456789abcdef_11", "personal-tv-0123456789abcdef0123456789abcdef")]
    [InlineData("m3u_abc", null)]
    [InlineData("something", null)]
    [InlineData(null, null)]
    public void KnowsWhichChannelsAreTheirs(string? id, string? tag) => Assert.Equal(tag, GuideTagger.TagFor(id));

    /// <summary>Asks Jellyfin's own code, with the same tags that Jellyfin copies from the tuner.</summary>
    private static bool IsVisible(ChannelInfo info, User user)
    {
        BaseItem.LibraryManager = Pretend<ILibraryManager>.New().Settings
            .On("GetCollectionFolders", _ => new List<Folder>()) as ILibraryManager;
        BaseItem.LocalizationManager = Pretend<ILocalizationManager>.New().It;
        return new LiveTvChannel { Id = Guid.NewGuid(), Name = info.Name, Tags = info.Tags }.IsVisible(user);
    }

    /// <summary>A clock on which nobody has to wait.</summary>
    private sealed class Hurry : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
}
