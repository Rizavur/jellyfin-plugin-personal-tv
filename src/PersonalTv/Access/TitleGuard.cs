using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PersonalTv.Library;

namespace PersonalTv.Access;

/// <summary>Looks at every film and show that comes in, and hides those that Jellyfin forgot to hide.</summary>
/// <remarks>
/// Films and shows are hidden by the tag of their library. Jellyfin works out whom a title is hidden from only when it
/// writes it down. If it does not know the new library yet at that moment, which can happen on a server that is busy,
/// the title shows to everyone until it is written again. So such a title gets the tag itself.
/// </remarks>
/// <param name="library">Keeps the titles.</param>
/// <param name="places">Where those of the plugin are.</param>
/// <param name="clock">Waits.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class TitleGuard(ILibraryManager library, ShelfPlaces places, TimeProvider clock, ILogger<TitleGuard> logger) : BackgroundService
{
    /// <summary>Titles come in many at a time, so they are looked at together.</summary>
    private static readonly TimeSpan _gather = TimeSpan.FromMilliseconds(200);

    /// <summary>How long to wait after something went wrong.</summary>
    private static readonly TimeSpan _pause = TimeSpan.FromSeconds(10);

    /// <summary>How many the database is asked about at once.</summary>
    private const int AtOnce = 500;

    private readonly ConcurrentDictionary<Guid, string> _new = new();
    private readonly SemaphoreSlim _news = new(0, 1);

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded += Seen;
        library.ItemUpdated += Seen;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= Seen;
        library.ItemUpdated -= Seen;
        return base.StopAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _news.Dispose();
        base.Dispose();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        await Try(LookAtAll, stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            await _news.WaitAsync(stoppingToken).ConfigureAwait(false);
            await Task.Delay(_gather, clock, stoppingToken).ConfigureAwait(false);
            await Try(LookAtNew, stoppingToken).ConfigureAwait(false);
        }
    }

    private void Seen(object? sender, ItemChangeEventArgs change)
    {
        if (places.Meaning(change.Item.Path) is not { } place)
        {
            return;
        }

        _new[change.Item.Id] = AccessTags.Of(place.Login);
        try
        {
            _news.Release();
        }
        catch (Exception problem) when (problem is SemaphoreFullException or ObjectDisposedException)
        {
            // It knows already, or the server is stopping.
        }
    }

    /// <summary>The server may have been switched off right between a title and its tag.</summary>
    private async Task LookAtAll(CancellationToken cancellation)
    {
        foreach (var (login, kind) in places.All())
        {
            if (library.FindByPath(places.Of(login, kind), true) is { } folder)
            {
                await Hide(new InternalItemsQuery { AncestorIds = [folder.Id] }, AccessTags.Of(login), cancellation).ConfigureAwait(false);
            }
        }
    }

    private async Task LookAtNew(CancellationToken cancellation)
    {
        foreach (var group in _new.ToList().GroupBy(title => title.Value))
        {
            foreach (var some in group.Select(title => title.Key).Chunk(AtOnce))
            {
                // Before the look, so that one that changes meanwhile is looked at again.
                Array.ForEach(some, id => _new.TryRemove(id, out _));
                try
                {
                    await Hide(new InternalItemsQuery { ItemIds = some }, group.Key, cancellation).ConfigureAwait(false);
                }
                catch
                {
                    Array.ForEach(some, id => _new[id] = group.Key);
                    throw;
                }
            }
        }
    }

    private async Task Hide(InternalItemsQuery query, string tag, CancellationToken cancellation)
    {
        // This is also how Jellyfin hides them, so it finds exactly those that would show.
        query.ExcludeInheritedTags = [tag];
        foreach (var title in library.GetItemList(query))
        {
            title.Tags = [.. title.Tags.Where(other => other != tag), tag];
            await library.UpdateItemsAsync([title], title.GetParent(), ItemUpdateType.MetadataEdit, cancellation).ConfigureAwait(false);
            LogHidden(tag);
        }
    }

    private async Task Try(Func<CancellationToken, Task> look, CancellationToken cancellation)
    {
        while (true)
        {
            try
            {
                await look(cancellation).ConfigureAwait(false);
                return;
            }
            catch (Exception problem) when (!cancellation.IsCancellationRequested)
            {
                LogFailed(problem);
                await Task.Delay(_pause, clock, cancellation).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Tag}: hid a title that showed to everyone")]
    private partial void LogHidden(string tag);

    [LoggerMessage(Level = LogLevel.Error, Message = "Some films and shows may show to people who may not watch them. Trying again soon")]
    private partial void LogFailed(Exception problem);
}
