using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using PersonalTv.Access;
using PersonalTv.Files;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using PersonalTv.Xtream;

namespace PersonalTv.CatchUp;

/// <summary>
/// Programmes that were already on, by channel and day. They change by the hour, so they are folders and no library.
/// </summary>
/// <remarks>
/// Jellyfin keeps one tree of folders for everybody, and removes from it what is not in the last answer. So this always
/// answers with everything, and the tag of the login hides it from those who may not watch.
/// </remarks>
/// <param name="logins">The logins.</param>
/// <param name="channels">Their channels.</param>
/// <param name="client">Asks for the programmes.</param>
/// <param name="links">Makes them play.</param>
/// <param name="server">This server.</param>
/// <param name="clock">Says what is over.</param>
public sealed class CatchUpChannel(
    LoginStore logins,
    ChannelStore channels,
    XtreamClient client,
    FileLinks links,
    IServerApplicationHost server,
    TimeProvider clock) : IChannel, ISupportsMediaProbe
{
    private const string DayFormat = "yyyyMMdd";

    /// <inheritdoc />
    public string Name => "Catch-Up TV";

    /// <inheritdoc />
    public string Description => "Programmes that were already on.";

    /// <summary>Gets something else every hour, so that Jellyfin asks again.</summary>
    public string DataVersion => string.Create(
        CultureInfo.InvariantCulture,
        $"{clock.GetUtcNow():yyyyMMddHH}-{string.Join('-', Shown().Select(login => HashCode.Combine(login.Id, login.Choice.Groups.Count)))}");

    /// <inheritdoc />
    public string HomePageUrl => string.Empty;

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.TvExtra],
    };

    /// <inheritdoc />
    public bool IsEnabledFor(string userId) =>
        Guid.TryParse(userId, out var id) && Shown().Any(login => login.Viewers.Contains(id));

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parts = query.FolderId?.Split('/') ?? [];
        List<ChannelItemInfo> items = parts switch
        {
            [] => await Channels(cancellationToken).ConfigureAwait(false),
            [var channel] when Find(channel) is var (login, stream) => await Days(login, stream, channel, cancellationToken).ConfigureAwait(false),
            [var channel, var day] when Find(channel) is var (login, stream) =>
                await Programmes(login, stream, channel, day, cancellationToken).ConfigureAwait(false),
            _ => [],
        };
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken) =>
        Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => [];

    private static ChannelItemInfo Folder(TvLogin login, string id, string name) => new()
    {
        Id = id,
        Name = name,
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container,
        MediaType = ChannelMediaType.Video,
        Tags = [AccessTags.Of(login.Id)],
    };

    private IEnumerable<TvLogin> Shown() => logins.All.Where(login => login.ShowsCatchUp);

    private (TvLogin Login, int Stream)? Find(string channel) =>
        ProviderTuner.Meaning(channel) is var (whose, stream) && logins.Find(whose) is { ShowsCatchUp: true } login ? (login, stream) : null;

    private async Task<List<ChannelItemInfo>> Channels(CancellationToken cancellation)
    {
        var folders = new List<ChannelItemInfo>();
        foreach (var login in Shown())
        {
            var shown = await channels.Shown(login, mayBeOld: true, cancellation).ConfigureAwait(false);
            foreach (var channel in shown.All.Where(channel => channel.ArchiveDays > 0))
            {
                var folder = Folder(login, ProviderTuner.IdOf(login.Id, channel.Stream), channel.Name);
                folder.ImageUrl = Uri.TryCreate(channel.Logo, UriKind.Absolute, out var logo) && logo.Scheme.StartsWith("http", StringComparison.Ordinal)
                    ? channel.Logo : null;
                folders.Add(folder);
            }
        }

        return folders;
    }

    private async Task<List<ChannelItemInfo>> Days(TvLogin login, int stream, string channel, CancellationToken cancellation) =>
        [.. from programme in await Archive(login, stream, cancellation).ConfigureAwait(false)
            group programme by Day(programme) into day
            orderby day.Key descending
            // Most apps sort by the name, so the days are in order only like this.
            select Folder(login, $"{channel}/{day.Key}", DateTime.ParseExact(day.Key, DayFormat, CultureInfo.InvariantCulture).ToString("yyyy-MM-dd dddd", CultureInfo.InvariantCulture))];

    private async Task<List<ChannelItemInfo>> Programmes(TvLogin login, int stream, string channel, string day, CancellationToken cancellation) =>
        [.. from programme in await Archive(login, stream, cancellation).ConfigureAwait(false)
            where Day(programme) == day
            let minutes = (int)Math.Ceiling((programme.End - programme.Start).TotalMinutes)
            let address = links.To(server.GetApiUrlForLocalAccess(allowHttps: false), login.Id, "timeshift", FileOf(programme, minutes, stream))
            select new ChannelItemInfo
            {
                Id = string.Create(CultureInfo.InvariantCulture, $"{channel}/{day}/{programme.Start.ToUnixTimeSeconds()}"),
                Name = string.Create(CultureInfo.InvariantCulture, $"{Here(programme):HH:mm} {programme.Title}"),
                Overview = programme.Text,
                Type = ChannelItemType.Media,
                MediaType = ChannelMediaType.Video,
                ContentType = ChannelMediaContentType.TvExtra,
                PremiereDate = programme.Start.UtcDateTime,
                DateCreated = programme.Start.UtcDateTime,
                RunTimeTicks = (programme.End - programme.Start).Ticks,
                Tags = [AccessTags.Of(login.Id)],
                MediaSources =
                [
                    new MediaSourceInfo
                    {
                        Path = address,
                        Protocol = MediaProtocol.Http,
                        Container = "ts",
                        RunTimeTicks = (programme.End - programme.Start).Ticks,
                    },
                ],
            }];

    /// <summary>What is over, but not so long ago that the provider has thrown it away.</summary>
    private async Task<IEnumerable<XtreamProgramme>> Archive(TvLogin login, int stream, CancellationToken cancellation)
    {
        var shown = await channels.Shown(login, mayBeOld: true, cancellation).ConfigureAwait(false);
        if (shown.Find(stream) is not { ArchiveDays: > 0 } channel)
        {
            return [];
        }

        var now = clock.GetUtcNow();
        var all = await client.GetProgrammes(login, stream, cancellation).ConfigureAwait(false);
        return all.Where(programme => programme.WallClock is { Length: 19 } && programme.End <= now && programme.Start >= now.AddDays(-channel.ArchiveDays))
            .OrderBy(programme => programme.Start).DistinctBy(programme => programme.Start);
    }

    private DateTimeOffset Here(XtreamProgramme programme) => TimeZoneInfo.ConvertTime(programme.Start, clock.LocalTimeZone);

    private string Day(XtreamProgramme programme) => Here(programme).ToString(DayFormat, CultureInfo.InvariantCulture);

    /// <summary>The archive wants the minutes and the start on the provider's own clock: "60/2026-12-25:20-00/11.ts".</summary>
    private static string FileOf(XtreamProgramme programme, int minutes, int stream) => string.Create(
        CultureInfo.InvariantCulture,
        $"{minutes}/{programme.WallClock![..10]}:{programme.WallClock[11..13]}-{programme.WallClock[14..16]}/{stream}.ts");
}
