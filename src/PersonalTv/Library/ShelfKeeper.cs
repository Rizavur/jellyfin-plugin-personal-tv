using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using PersonalTv.Access;
using PersonalTv.Files;
using PersonalTv.Logins;
using PersonalTv.Xtream;

namespace PersonalTv.Library;

/// <summary>
/// Gives each login libraries of its own in Jellyfin, for films and for shows. So they look and work like all others,
/// in every app: posters, seasons, the next episode, the place in a film.
/// </summary>
/// <remarks>
/// A library carries the tag of its login, and Jellyfin hides everything in it from everyone who may not see the tag.
/// That works only for what comes into the library after it has the tag, so the files are written last.
/// </remarks>
/// <param name="logins">The logins.</param>
/// <param name="titles">Their films and shows.</param>
/// <param name="places">Where the files are.</param>
/// <param name="links">What is in them.</param>
/// <param name="library">Jellyfin's libraries.</param>
/// <param name="providers">Reads a library again.</param>
/// <param name="users">The accounts.</param>
/// <param name="server">This server.</param>
/// <param name="files">The disk, as Jellyfin sees it.</param>
/// <param name="tasks">What Jellyfin does in the background.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class ShelfKeeper(
    LoginStore logins,
    TitleStore titles,
    ShelfPlaces places,
    FileLinks links,
    ILibraryManager library,
    IProviderManager providers,
    IUserManager users,
    IServerApplicationHost server,
    IFileSystem files,
    ITaskManager tasks,
    ILogger<ShelfKeeper> logger)
{
    /// <summary>Asks for everything to be brought up to date, in the background.</summary>
    public void UpdateSoon() => tasks.CancelIfRunningAndQueue<ShelfUpdate>();

    /// <summary>Makes the libraries match the logins and what their providers have.</summary>
    /// <param name="progress">How far it is, up to 100.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>Ends when the files are written. Jellyfin reads them after that.</returns>
    public async Task Update(IProgress<double> progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var wanted = (from login in logins.All
                      from kind in Enum.GetValues<TitleKind>()
                      where login.ChoiceOf(kind) is { IsOn: true, Groups.Count: > 0 }
                      select (Login: login, Kind: kind)).ToList();
        foreach (var (login, kind) in places.All().Except(wanted.Select(place => (place.Login.Id, place.Kind))).ToList())
        {
            await TakeAway(login, kind).ConfigureAwait(false);
        }

        foreach (var (index, (login, kind)) in wanted.Index())
        {
            var done = 100.0 * index / wanted.Count;
            var share = new Progress<double>(part => progress.Report(done + (part * 100 / wanted.Count)));
            try
            {
                await Fill(login, kind, share, cancellation).ConfigureAwait(false);
            }
            catch (XtreamException problem)
            {
                // Everything stays as it is until the next time.
                LogMissing(login, kind, problem.Problem);
            }
        }

        progress.Report(100);
    }

    private async Task Fill(TvLogin login, TitleKind kind, IProgress<double> progress, CancellationToken cancellation)
    {
        var all = await titles.Everything(login, kind, mayBeOld: false, cancellation).ConfigureAwait(false);
        var chosen = all.Titles.Where(login.ChoiceOf(kind).Has).ToList();
        var place = places.Of(login.Id, kind);
        var entry = await Library(login, kind, place, cancellation).ConfigureAwait(false);
        var address = server.GetApiUrlForLocalAccess(allowHttps: false);

        Shelf shelf;
        if (kind == TitleKind.Film)
        {
            shelf = Shelf.OfFilms(chosen.Where(film => film.Extension is not null), film => Link("movie", film.Id, film.Extension!));
        }
        else
        {
            var shows = new List<(XtreamTitle, IReadOnlyList<XtreamEpisode>?)>();
            foreach (var show in chosen)
            {
                // One after the other. Hundreds of questions at once look like an attack to a provider.
                shows.Add((show, await titles.Episodes(login, show, cancellation).ConfigureAwait(false)));
                progress.Report((double)shows.Count / chosen.Count);
            }

            shelf = Shelf.OfShows(shows, episode => Link("series", episode.Id, episode.Extension));
        }

        if (shelf.Write(place))
        {
            LogWritten(login, kind, chosen.Count);
            providers.QueueRefresh(entry.Id, new MetadataRefreshOptions(new DirectoryService(files)), RefreshPriority.High);
        }

        string Link(string what, int id, string extension) =>
            links.To(address, login.Id, what, string.Create(CultureInfo.InvariantCulture, $"{id}.{extension}"));
    }

    /// <summary>Finds the library in Jellyfin, or makes it. Whoever may not watch never sees it.</summary>
    private async Task<BaseItem> Library(TvLogin login, TitleKind kind, string place, CancellationToken cancellation)
    {
        Shelf.Prepare(place);
        if (Find(place) is null)
        {
            var name = $"{login.Name} {(kind == TitleKind.Film ? "Films" : "Shows")}";
            var options = new LibraryOptions
            {
                PathInfos = [new MediaPathInfo(place)],
                // This plugin says when there is something new. And nothing may load whole films from the provider.
                EnableRealtimeMonitor = false,
                EnableChapterImageExtraction = false,
                EnableTrickplayImageExtraction = false,
                AutomaticRefreshIntervalDays = 0,
            };
            await library.AddVirtualFolder(name, kind == TitleKind.Film ? CollectionTypeOptions.movies : CollectionTypeOptions.tvshows, options, false)
                .ConfigureAwait(false);
        }

        var entry = Find(place) is { ItemId: { } id } && library.GetItemById(Guid.Parse(id)) is { } found
            ? found : throw new InvalidOperationException("Jellyfin has not made the library");
        var tag = AccessTags.Of(login.Id);
        if (!entry.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
        {
            entry.Tags = [.. entry.Tags, tag];
            await entry.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellation).ConfigureAwait(false);
        }

        await Allow(login, entry.Id).ConfigureAwait(false);
        return entry;
    }

    /// <summary>Some accounts may use only certain libraries. For those who watch with the login, this is one of them.</summary>
    private async Task Allow(TvLogin login, Guid entry)
    {
        foreach (var viewer in login.Viewers)
        {
            if (users.GetUserById(viewer) is not { } user || user.HasPermission(PermissionKind.EnableAllFolders)
                || user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders) is var allowed && allowed.Contains(entry))
            {
                continue;
            }

            user.SetPreference(PreferenceKind.EnabledFolders, [.. allowed, entry]);
            await users.UpdateUserAsync(user).ConfigureAwait(false);
        }
    }

    private async Task TakeAway(Guid login, TitleKind kind)
    {
        if (Find(places.Of(login, kind)) is { Name: { } name })
        {
            await library.RemoveVirtualFolder(name, false).ConfigureAwait(false);
        }

        places.Remove(login, kind);
    }

    private VirtualFolderInfo? Find(string place) =>
        library.GetVirtualFolders().FirstOrDefault(folder => folder.Locations.Contains(place, StringComparer.Ordinal));

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: no list ({Kind}, {Problem})")]
    private partial void LogMissing(TvLogin login, TitleKind kind, XtreamProblem problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Login}: {Count} titles in the library ({Kind})")]
    private partial void LogWritten(TvLogin login, TitleKind kind, int count);
}
