using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PersonalTv.Tuner;

namespace PersonalTv.Access;

/// <summary>
/// Puts the tag of the login on every programme too.
/// </summary>
/// <remarks>
/// Jellyfin hides what is inside something hidden, but its lists of programmes do not look at the channel. Without
/// this, "On now" and the search would show everyone what is on everybody's channels. Jellyfin writes the tags of a
/// programme itself, offers no way to add one, and tells nobody about new programmes. So this follows it from channel
/// to channel: <see cref="Follow"/> when it asks for the programmes, <see cref="Finish"/> when it has written them.
/// </remarks>
/// <param name="library">Keeps the programmes.</param>
/// <param name="clock">Waits.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class GuideTagger(ILibraryManager library, TimeProvider clock, ILogger<GuideTagger> logger) : BackgroundService
{
    /// <summary>Usually everything is over before the first look.</summary>
    private static readonly TimeSpan _look = TimeSpan.FromMilliseconds(300);

    /// <summary>How long to wait after something went wrong.</summary>
    private static readonly TimeSpan _pause = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _turn = new(1);
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _following;

    /// <summary>The tag that a channel needs.</summary>
    /// <param name="id">What Jellyfin calls it.</param>
    /// <returns>The tag, or null if it belongs to another tuner.</returns>
    internal static string? TagFor(string? id) => ProviderTuner.Meaning(id) is { } place ? AccessTags.Of(place.Login) : null;

    /// <summary>
    /// Jellyfin is about to write the programmes of a channel. Before it goes on, it can spend minutes on their
    /// pictures, and meanwhile the titles would show.
    /// </summary>
    /// <param name="id">What Jellyfin calls the channel.</param>
    public void Follow(string id)
    {
        var following = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        // It writes one channel after the other, so the last one is done.
        Interlocked.Exchange(ref _following, following)?.Cancel();
        _ = Run(following.Token);

        async Task Run(CancellationToken cancellation)
        {
            try
            {
                for (var looks = 0; looks < 3000; looks++)
                {
                    await Task.Delay(_look, clock, cancellation).ConfigureAwait(false);
                    var found = library.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = [BaseItemKind.LiveTvChannel],
                        ExternalId = id,
                    });
                    foreach (var channel in found)
                    {
                        await Try(channel, cancellation).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The next channel, or the end.
            }
        }
    }

    /// <summary>Jellyfin has written the programmes of a channel.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>Ends when they are tagged, or when something went wrong. Then it is tried again later.</returns>
    public async Task Finish(BaseItem channel, CancellationToken cancellation)
    {
        Interlocked.Exchange(ref _following, null)?.Cancel();
        if (!await Try(channel, cancellation).ConfigureAwait(false))
        {
            _ = TryUntilItWorks(channel, _closing.Token);
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _closing.Cancel();
        base.Dispose();
    }

    /// <summary>The server may have been switched off right between a programme and its tag.</summary>
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        foreach (var channel in library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.LiveTvChannel] }))
        {
            await Finish(channel, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task TryUntilItWorks(BaseItem channel, CancellationToken cancellation)
    {
        try
        {
            do
            {
                await Task.Delay(_pause, clock, cancellation).ConfigureAwait(false);
            }
            while (!await Try(channel, cancellation).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // The next start looks at every channel.
        }
    }

    private async Task<bool> Try(BaseItem channel, CancellationToken cancellation)
    {
        if (TagFor(channel.ExternalId) is not { } tag)
        {
            return true;
        }

        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await Tag(channel, tag).ConfigureAwait(false);
            return true;
        }
        catch (Exception problem)
        {
            LogFailed(problem);
            return false;
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Tags every programme of a channel that has no tag yet.</summary>
    private async Task Tag(BaseItem channel, string tag)
    {
        var programmes = library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.LiveTvProgram],
            ChannelIds = [channel.Id],
            // This is also how Jellyfin hides them, so it finds exactly those that would show.
            ExcludeInheritedTags = [tag],
        });
        if (programmes.Count == 0)
        {
            return;
        }

        foreach (var programme in programmes)
        {
            programme.Tags = [.. programme.Tags.Where(other => other != tag), tag];
        }

        await library.UpdateItemsAsync(programmes, channel, ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Some titles in the guide may show to people who may not watch them. Trying again soon")]
    private partial void LogFailed(Exception problem);
}
