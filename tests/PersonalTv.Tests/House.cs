using System.Collections.Concurrent;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalTv.Access;
using PersonalTv.CatchUp;
using PersonalTv.Files;
using PersonalTv.Guide;
using PersonalTv.Library;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using PersonalTv.Xtream;

namespace PersonalTv.Tests;

/// <summary>A server with some accounts, and everything of the plugin in it.</summary>
internal sealed class House : IDisposable
{
    private readonly List<IScheduledTaskWorker> _updates = [UpdateTask("RefreshGuide"), UpdateTask("RefreshInternetChannels")];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "personal-tv-" + Guid.NewGuid().ToString("N"));

    public House(params string[] names)
    {
        foreach (var name in names)
        {
            Add(name);
        }

        var (users, settings) = Pretend<IUserManager>.New();
        Users = users;
        UserEvents = settings
            .On("GetUsersIds", _ => Accounts.Keys.ToList())
            .On("GetUserById", id => Accounts.GetValueOrDefault((Guid)id[0]!))
            .On("UpdateUserAsync", _ =>
            {
                Changes++;
                return Task.CompletedTask;
            });
        var (configuration, about) = Pretend<IConfigurationManager>.New();
        about.On("GetConfiguration", _ => Television).On("SaveConfiguration", _ => null);
        var (tasks, tasksSettings) = Pretend<ITaskManager>.New();
        tasksSettings.On("get_ScheduledTasks", _ => _updates)
            .On("QueueScheduledTask", task =>
            {
                var key = ((IScheduledTask)task[0]!).Key;
                GuideUpdates += key == "RefreshGuide" ? 1 : 0;
                CatchUpUpdates += key == "RefreshInternetChannels" ? 1 : 0;
                return null;
            })
            .On("CancelIfRunningAndQueue", _ =>
            {
                ShelfUpdates++;
                return null;
            });
        var (server, serverSettings) = Pretend<IServerApplicationHost>.New();
        serverSettings.On("GetApiUrlForLocalAccess", _ => "http://127.0.0.1:8096");

        var (library, librarySettings) = Pretend<ILibraryManager>.New();
        librarySettings.On("GetItemList", query => ((InternalItemsQuery)query[0]!).IncludeInheritedTags is { Length: > 0 } tags
            ? Library.Where(item => item.Tags.Intersect(tags).Any()).ToList() : Library);

        Logins = new LoginStore(_folder);
        Client = new XtreamClient();
        Channels = new ChannelStore(Client, Path.Combine(_folder, "cache"), NullLogger<ChannelStore>.Instance);
        Guides = new GuideStore(Client, TimeProvider.System, NullLogger<GuideStore>.Instance);
        Access = new AccessKeeper(Logins, Users, library, NullLogger<AccessKeeper>.Instance);
        Titles = new TitleStore(Client, Path.Combine(_folder, "titles"), TimeProvider.System, NullLogger<TitleStore>.Instance);
        Places = new ShelfPlaces(Path.Combine(_folder, "library"));
        Links = new FileLinks(_folder);
        Relay = new FileRelay(Client, Lines, NullLogger<FileRelay>.Instance);
        CatchUp = new CatchUpChannel(Logins, Channels, Client, Links, server, Clock);
        var shelves = new ShelfKeeper(
            Logins,
            Titles,
            Places,
            Links,
            library,
            Pretend<IProviderManager>.New().It,
            Users,
            server,
            Pretend<IFileSystem>.New().It,
            tasks,
            NullLogger<ShelfKeeper>.Instance);
        Tuner = new ProviderTuner(Logins, Channels, Client, Lines, server, NullLogger<ProviderTuner>.Instance);
        Tagger = new GuideTagger(library, TimeProvider.System, NullLogger<GuideTagger>.Instance);
        Guide = new ProviderGuide(Logins, Channels, Guides, Tagger);
        Keeper = new LoginKeeper(Logins, Access, Client, Channels, Guides, Titles, shelves, new TunerSettings(configuration, tasks));
    }

    public ConcurrentDictionary<Guid, User> Accounts { get; } = new();

    public IUserManager Users { get; }

    public Pretend<IUserManager> UserEvents { get; }

    public LiveTvOptions Television { get; } = new();

    /// <summary>What Jellyfin finds, whatever it is asked for.</summary>
    public List<BaseItem> Library { get; } = [];

    public LoginStore Logins { get; }

    public XtreamClient Client { get; }

    public ChannelStore Channels { get; }

    public GuideStore Guides { get; }

    public AccessKeeper Access { get; }

    public ProviderTuner Tuner { get; }

    public GuideTagger Tagger { get; }

    public ProviderGuide Guide { get; }

    public LoginKeeper Keeper { get; }

    public TitleStore Titles { get; }

    public ShelfPlaces Places { get; }

    public FileLinks Links { get; }

    public Lines Lines { get; } = new();

    public FileRelay Relay { get; }

    public CatchUpChannel CatchUp { get; }

    public StoppedClock Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds(1798210000));

    /// <summary>How often an account was written.</summary>
    public int Changes { get; private set; }

    public int GuideUpdates { get; private set; }

    public int CatchUpUpdates { get; private set; }

    public int ShelfUpdates { get; private set; }

    public string Folder => _folder;

    public User Add(string name)
    {
        var user = new User(name, "Password", "Reset") { Id = Guid.NewGuid() };
        user.AddDefaultPermissions();
        user.AddDefaultPreferences();
        user.SetPermission(PermissionKind.EnableLiveTvAccess, true);
        Accounts[user.Id] = user;
        return user;
    }

    public User Person(string name) => Accounts.Values.Single(user => user.Username == name);

    public static string[] HiddenFrom(User user) => user.GetPreference(PreferenceKind.BlockedTags);

    public void Dispose()
    {
        Tagger.Dispose();
        Keeper.Dispose();
        Access.Dispose();
        Channels.Dispose();
        Titles.Dispose();
        Client.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static IScheduledTaskWorker UpdateTask(string key)
    {
        var (task, taskSettings) = Pretend<IScheduledTask>.New();
        taskSettings.On("get_Key", _ => key);
        var (worker, workerSettings) = Pretend<IScheduledTaskWorker>.New();
        workerSettings.On("get_ScheduledTask", _ => task).On("get_State", _ => TaskState.Idle);
        return worker;
    }
}
