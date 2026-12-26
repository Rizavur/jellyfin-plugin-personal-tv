using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;
using PersonalTv.Access;
using PersonalTv.Files;
using PersonalTv.Logins;
using PersonalTv.Xtream;

namespace PersonalTv.Tuner;

/// <summary>
/// Shows every login to Jellyfin as a tuner. Jellyfin then does the rest by itself: the guide, recording, and changing
/// the picture for players that cannot take it as it is.
/// </summary>
/// <param name="logins">The logins.</param>
/// <param name="channels">Their channels.</param>
/// <param name="client">Opens a channel.</param>
/// <param name="lines">Counts the connections.</param>
/// <param name="server">This server.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class ProviderTuner(
    LoginStore logins,
    ChannelStore channels,
    XtreamClient client,
    Lines lines,
    IServerApplicationHost server,
    ILogger<ProviderTuner> logger) : ITunerHost
{
    /// <summary>What Jellyfin calls this kind of tuner in its settings.</summary>
    public const string Kind = "personal-tv";

    /// <summary>How long to wait for a connection that somebody else is about to give back.</summary>
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(10);

    /// <summary>Whoever opened a channel begins to read well before this. Longer without a viewer, and it is forgotten.</summary>
    private static readonly TimeSpan _briefly = TimeSpan.FromSeconds(5);

    private readonly ChannelMemory _memory = new();
    private volatile Kept? _kept;

    private sealed record Kept(IReadOnlyList<TvLogin> Logins, List<ChannelInfo> Channels);

    /// <inheritdoc />
    public string Name => "Personal TV";

    /// <inheritdoc />
    public string Type => Kind;

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <summary>Names a channel, so that it stays the same one when its name or number changes.</summary>
    /// <param name="login">The id of the login.</param>
    /// <param name="stream">The provider's id of the channel.</param>
    /// <returns>Such as "personal-tv_…_123".</returns>
    public static string IdOf(Guid login, int stream) =>
        string.Create(CultureInfo.InvariantCulture, $"{Kind}_{login:N}_{stream}");

    /// <summary>The opposite of <see cref="IdOf"/>.</summary>
    /// <param name="id">The id.</param>
    /// <returns>What it means, or null if it belongs to another tuner.</returns>
    public static (Guid Login, int Stream)? Meaning(string? id) =>
        id?.Split('_') is [Kind, var login, var stream] && Guid.TryParseExact(login, "N", out var whose)
        && int.TryParse(stream, NumberStyles.None, CultureInfo.InvariantCulture, out var which)
            ? (whose, which)
            : null;

    /// <inheritdoc />
    public async Task<List<ChannelInfo>> GetChannels(bool enableCache, CancellationToken cancellationToken)
    {
        // Jellyfin asks once more for every channel while it updates the guide.
        var all = logins.All;
        if (enableCache && _kept is { } kept && ReferenceEquals(kept.Logins, all))
        {
            return kept.Channels;
        }

        var found = new List<ChannelInfo>();
        foreach (var login in all)
        {
            try
            {
                var groups = (await channels.Everything(login, enableCache, cancellationToken).ConfigureAwait(false)).Groups
                    .DistinctBy(group => group.Id).ToDictionary(group => group.Id, group => group.Name);
                // The list was asked for just now, so this does not ask again.
                var shown = await channels.Shown(login, mayBeOld: true, cancellationToken).ConfigureAwait(false);
                found.AddRange(shown.All.Select(channel => Info(login, channel, groups.GetValueOrDefault(channel.Group))));
            }
            catch (XtreamException problem)
            {
                LogMissing(login, problem.Problem);
            }
        }

        _kept = new Kept(all, found);
        return found;
    }

    /// <inheritdoc />
    public Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken) =>
        Task.FromResult<List<MediaSourceInfo>>(
            Meaning(channelId) is { } place && logins.Find(place.Login) is not null ? [Source(channelId)] : []);

    /// <inheritdoc />
    public async Task<ILiveStream> GetChannelStream(
        string channelId,
        string streamId,
        IList<ILiveStream> currentLiveStreams,
        CancellationToken cancellationToken)
    {
        // This is how Jellyfin learns that it has to ask the next tuner.
        var (whose, stream) = Meaning(channelId) ?? throw new FileNotFoundException();
        var login = logins.Find(whose) ?? throw new FileNotFoundException();
        await MakeRoom(login, currentLiveStreams, cancellationToken).ConfigureAwait(false);

        // A film gives its connection back after each piece, so this is not for long.
        var line = await lines.Take(login, _patience, cancellationToken).ConfigureAwait(false)
            ?? throw new LiveTvConflictException("Everything that this login allows at the same time is in use.");
        var live = new ChannelStream(client, login, stream, line, Source(channelId), server.GetApiUrlForLocalAccess(), _memory, logger);
        await live.Open(cancellationToken).ConfigureAwait(false);
        return live;
    }

    /// <inheritdoc />
    public Task<List<TunerHostInfo>> DiscoverDevices(int discoveryDurationMs, CancellationToken cancellationToken) =>
        Task.FromResult<List<TunerHostInfo>>([]);

    /// <summary>
    /// If somebody changes the channel while the last one still opens, or an app crashes, nobody closes that channel. It
    /// must not keep others from watching.
    /// </summary>
    private static async Task MakeRoom(TvLogin login, IList<ILiveStream> live, CancellationToken cancellationToken)
    {
        var tuner = login.Id.ToString("N", CultureInfo.InvariantCulture);
        while (login.Connections > 0)
        {
            var open = live.Where(channel => channel.TunerHostId == tuner && channel.EnableStreamSharing).ToList();
            if (open.Count < login.Connections)
            {
                return;
            }

            var forgotten = open.OfType<ChannelStream>().MaxBy(channel => channel.Unwatched);
            if (forgotten?.Unwatched is not { } since)
            {
                throw new LiveTvConflictException("Everything that this login allows at the same time is in use.");
            }

            if (since >= _briefly)
            {
                await forgotten.Close().ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static ChannelInfo Info(TvLogin login, XtreamChannel channel, string? group)
    {
        var id = IdOf(login.Id, channel.Stream);
        return new ChannelInfo
        {
            Id = id,
            TunerChannelId = id,
            TunerHostId = login.Id.ToString("N", CultureInfo.InvariantCulture),
            Name = channel.Name,
            Number = channel.Number > 0 ? channel.Number.ToString(CultureInfo.InvariantCulture) : null,
            ImageUrl = Uri.TryCreate(channel.Logo, UriKind.Absolute, out var logo) && logo.Scheme.StartsWith("http", StringComparison.Ordinal)
                ? channel.Logo : null,
            ChannelGroup = group,
            // The first one keeps it away from everybody who may not watch.
            Tags = group is null ? [AccessTags.Of(login.Id)] : [AccessTags.Of(login.Id), group],
        };
    }

    /// <summary>What a player is told before the channel is open. There is no address in it on purpose.</summary>
    private static MediaSourceInfo Source(string channel) => new()
    {
        Id = channel,
        Protocol = MediaProtocol.Http,
        EncoderProtocol = MediaProtocol.Http,
        Container = "ts",
        IsInfiniteStream = true,
        IsRemote = false,
        RequiresOpening = true,
        RequiresClosing = true,
        // Otherwise Jellyfin converts every channel, also for players that could take it as it is.
        SupportsDirectPlay = true,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
        IgnoreDts = true,
        AnalyzeDurationMs = 1500,
        // Which ones there really are is known once it plays.
        MediaStreams =
        [
            new MediaStream { Type = MediaStreamType.Video, Index = -1, IsInterlaced = true },
            new MediaStream { Type = MediaStreamType.Audio, Index = -1 },
        ],
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: no channels ({Problem})")]
    private partial void LogMissing(TvLogin login, XtreamProblem problem);
}
