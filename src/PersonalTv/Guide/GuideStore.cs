using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PersonalTv.Logins;
using PersonalTv.Xtream;

namespace PersonalTv.Guide;

/// <summary>
/// The guide of each login. Jellyfin asks for one channel after the other, and this asks the provider only once.
/// </summary>
/// <param name="client">Asks the provider.</param>
/// <param name="clock">Tells the time.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class GuideStore(XtreamClient client, TimeProvider clock, ILogger<GuideStore> logger)
{
    /// <summary>Longer than one update of the guide takes, and shorter than the time between two.</summary>
    private static readonly TimeSpan _freshness = TimeSpan.FromHours(3);

    /// <summary>How long a provider is left alone after it did not answer.</summary>
    private static readonly TimeSpan _pause = TimeSpan.FromMinutes(5);

    private readonly Dictionary<Guid, Kept> _guides = [];
    private readonly ConcurrentDictionary<Guid, Dictionary<string, List<XtreamProgramme>>> _last = new();

    private sealed record Kept(DateTimeOffset Since, HashSet<string> Channels, Task<Dictionary<string, List<XtreamProgramme>>?> Guide);

    /// <summary>Gets the programmes of a channel.</summary>
    /// <param name="login">The login.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="shown">All channels of this login that are shown.</param>
    /// <param name="cancellation">Stops waiting.</param>
    /// <returns>
    /// The programmes, in order. If the provider does not answer, those of last time. Never an error, because Jellyfin
    /// then keeps every old channel, also those of others.
    /// </returns>
    public async Task<IReadOnlyList<XtreamProgramme>> Get(
        TvLogin login,
        XtreamChannel channel,
        IReadOnlyList<XtreamChannel> shown,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.GuideId is null)
        {
            return [];
        }

        try
        {
            // Without a guide in one piece, each channel is asked for by itself.
            var guide = await Whole(login, channel.GuideId, shown).WaitAsync(cancellation).ConfigureAwait(false);
            return guide?.GetValueOrDefault(channel.GuideId, [])
                ?? await client.GetProgrammes(login, channel.Stream, cancellation).ConfigureAwait(false);
        }
        catch (XtreamException problem)
        {
            LogMissing(login, channel.Stream, problem.Problem);
            return _last.GetValueOrDefault(login.Id)?.GetValueOrDefault(channel.GuideId) ?? [];
        }
    }

    /// <summary>Forgets a guide, so that it is asked for again.</summary>
    /// <param name="login">The id of the login.</param>
    public void Forget(Guid login)
    {
        lock (_guides)
        {
            _guides.Remove(login);
        }

        _last.TryRemove(login, out _);
    }

    /// <summary>Asks again at once if the provider did not answer last time.</summary>
    /// <param name="login">The id of the login.</param>
    public void TryAgain(Guid login)
    {
        lock (_guides)
        {
            if (_guides.TryGetValue(login, out var kept) && kept.Guide.IsFaulted)
            {
                _guides.Remove(login);
            }
        }
    }

    private Task<Dictionary<string, List<XtreamProgramme>>?> Whole(TvLogin login, string wanted, IReadOnlyList<XtreamChannel> shown)
    {
        var now = clock.GetUtcNow();
        lock (_guides)
        {
            if (_guides.TryGetValue(login.Id, out var kept) && kept.Channels.Contains(wanted)
                && now - kept.Since < (kept.Guide.IsFaulted || kept.Guide.IsCanceled ? _pause : _freshness))
            {
                return kept.Guide;
            }

            var channels = shown.Select(channel => channel.GuideId).OfType<string>().Append(wanted)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Shared by everyone who waits, so nobody's leaving may stop it. It ends by itself.
            var guide = Task.Run(() => Fetch(login, channels, now));
            _guides[login.Id] = new Kept(now, channels, guide);
            return guide;
        }
    }

    private async Task<Dictionary<string, List<XtreamProgramme>>?> Fetch(TvLogin login, HashSet<string> channels, DateTimeOffset now)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        try
        {
            var guide = await client.OpenGuide(login, limit.Token).ConfigureAwait(false);
            await using (guide.ConfigureAwait(false))
            {
                return _last[login.Id] = await GuideReader.Read(guide, channels, now.AddHours(-1), limit.Token).ConfigureAwait(false);
            }
        }
        catch (XtreamException problem) when (problem.Problem is XtreamProblem.NotAProvider)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: no new guide for channel {Stream} ({Problem}), so the last one stays")]
    private partial void LogMissing(TvLogin login, int stream, XtreamProblem problem);
}
