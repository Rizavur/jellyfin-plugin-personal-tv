using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Entities;

namespace PersonalTv.Tuner;

/// <summary>What Jellyfin found out about channels that <see cref="ChannelFacts"/> cannot read. Until the next start.</summary>
internal sealed class ChannelMemory
{
    private readonly ConcurrentDictionary<string, (int Kind, IReadOnlyList<MediaStream> Streams)> _known = new();

    /// <summary>What was in a channel the last time, if it still has the same kind of picture.</summary>
    public IReadOnlyList<MediaStream>? Of(string channel, int kind) =>
        kind >= 0 && _known.TryGetValue(channel, out var last) && last.Kind == kind ? last.Streams : null;

    /// <summary>Remembers what is in a channel, if Jellyfin found it.</summary>
    public void Keep(string channel, int kind, IReadOnlyList<MediaStream> streams)
    {
        if (kind >= 0 && streams.Any(stream => stream.Type == MediaStreamType.Video && stream.Codec is not null))
        {
            _known[channel] = (kind, streams);
        }
    }
}
