using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Providers;

namespace PersonalTv.Access;

/// <summary>
/// Takes part when Jellyfin refreshes a channel, which it does right after it has written the programmes. Jellyfin finds
/// this class by itself.
/// </summary>
/// <param name="tagger">Tags the programmes.</param>
public sealed class ChannelStep(GuideTagger tagger) : ICustomMetadataProvider<LiveTvChannel>, IHasItemChangeMonitor, IForcedProvider
{
    /// <inheritdoc />
    public string Name => "Personal TV";

    /// <summary>Always says yes for channels of this plugin. Jellyfin leaves the step out otherwise.</summary>
    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
    {
        ArgumentNullException.ThrowIfNull(item);
        return GuideTagger.TagFor(item.ExternalId) is not null;
    }

    /// <inheritdoc />
    public async Task<ItemUpdateType> FetchAsync(LiveTvChannel item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        await tagger.Finish(item, cancellationToken).ConfigureAwait(false);
        return ItemUpdateType.None;
    }
}
