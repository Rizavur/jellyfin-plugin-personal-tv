using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Entities;

namespace PersonalTv.Tuner;

/// <summary>
/// Finds out what is in a channel from its first moments. Otherwise Jellyfin waits for three seconds and then starts a
/// program that looks for some more, every time that somebody begins to watch.
/// </summary>
/// <remarks>
/// It knows H.264 and H.265 with the usual sounds, which is nearly everything on television. For anything else, Jellyfin
/// looks by itself as before.
/// </remarks>
internal sealed class ChannelFacts
{
    /// <summary>What a picture is like stands at its beginning, if it does at all.</summary>
    private const int Beginning = 4 * 1024;

    /// <summary>More than enough for several frames of sound.</summary>
    private const int Most = 64 * 1024;

    /// <summary>A channel says several times in a second what is in it. If it does not, it is none.</summary>
    private const int MostWithoutMap = 1024 * 1024;

    /// <summary>What a channel in HD needs, until its size is known.</summary>
    private const int UsualBits = 8_000_000;

    private const int Avc = 0x1B;
    private const int Hevc = 0x24;

    private readonly List<byte> _waiting = [];
    private readonly Dictionary<int, List<byte>> _parts = [];
    private int _seen;
    private int _map = -1;
    private int _picture = -1;
    private int _sound = -1;
    private SoundFacts.Kind _soundKind;
    private string? _soundName;
    private volatile bool _hasNames;
    private MediaStream? _pictureFacts;
    private MediaStream? _soundFacts;

    /// <summary>Gets the picture and the sound, or null as long as they are not known.</summary>
    public IReadOnlyList<MediaStream>? Streams { get; private set; }

    /// <summary>
    /// Gets what is known so far, or null if that is nothing. The names are there at once, but some channels say only
    /// every few seconds what their picture is like.
    /// </summary>
    public IReadOnlyList<MediaStream>? SoFar => Streams ?? (!_hasNames || IsStrange ? null :
    [
        _pictureFacts ?? new() { Type = MediaStreamType.Video, Index = -1, Codec = PictureKind == Hevc ? "hevc" : "h264", BitRate = UsualBits },
        _soundFacts ?? new() { Type = MediaStreamType.Audio, Index = -1, Codec = _soundName },
    ]);

    /// <summary>Gets a value indicating whether there is something in it that this cannot read.</summary>
    public bool IsStrange { get; private set; }

    /// <summary>Gets the number that the channel gives its kind of picture, or -1 as long as that is not known.</summary>
    public int PictureKind { get; private set; } = -1;

    /// <summary>Takes the next bytes.</summary>
    public void Add(ReadOnlySpan<byte> bytes)
    {
        if (Streams is not null || IsStrange)
        {
            return;
        }

        _seen += bytes.Length;
        IsStrange = _map < 0 && _seen > MostWithoutMap;
        _waiting.AddRange(bytes);
        var all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_waiting);
        var at = 0;
        while (at + LiveBuffer.Packet <= all.Length && Streams is null && !IsStrange)
        {
            var next = at + LiveBuffer.Packet;
            if (all[at] != LiveBuffer.Sync || (next < all.Length && all[next] != LiveBuffer.Sync))
            {
                at++;
                continue;
            }

            Take(all.Slice(at, LiveBuffer.Packet));
            at += LiveBuffer.Packet;
        }

        _waiting.RemoveRange(0, at);
    }

    private void Take(ReadOnlySpan<byte> packet)
    {
        var place = ((packet[1] & 0x1F) << 8) | packet[2];
        var isStart = (packet[1] & 0x40) != 0;
        var begin = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
        if ((packet[3] & 0x10) == 0 || begin >= packet.Length || (packet[3] & 0xC0) != 0)
        {
            return;
        }

        var content = packet[begin..];
        if (place == 0 && _map < 0)
        {
            _map = Table(place, 0, isStart, content) is { } list ? FirstChannel(list) : -1;
        }
        else if (place == _map && _picture < 0 && _sound < 0)
        {
            if (Table(place, 2, isStart, content) is { } map)
            {
                ReadMap(map);
            }
        }
        else if (place == _picture && _pictureFacts is null)
        {
            var picture = Gather(place, isStart, content);
            _pictureFacts = PictureKind == Hevc ? HevcFacts.Read(picture) : PictureFacts.Read(picture);
            Finish();
        }
        else if (place == _sound && _soundFacts is null)
        {
            _soundFacts = SoundFacts.Read(_soundKind, Gather(place, isStart, content));
            Finish();
        }
    }

    private void Finish()
    {
        if (_pictureFacts is not null && _soundFacts is not null)
        {
            // Jellyfin says it the same way: the first picture and the first sound, wherever they are.
            _pictureFacts.Index = _soundFacts.Index = -1;
            Streams = [_pictureFacts, _soundFacts];
            _parts.Clear();
        }
    }

    /// <summary>Puts the content of several packets together: the sound from its first beginning, the picture always anew.</summary>
    private ReadOnlySpan<byte> Gather(int place, bool isStart, ReadOnlySpan<byte> content)
    {
        if (isStart && (place == _picture || !_parts.ContainsKey(place)))
        {
            _parts[place] = [];
        }

        if (!_parts.TryGetValue(place, out var part) || (place == _picture && part.Count > Beginning))
        {
            return [];
        }

        if (isStart && content.Length > 8 && content[0] == 0 && content[1] == 0 && content[2] == 1)
        {
            // Times and the like, between the pieces.
            content = content[Math.Min(content.Length, 9 + content[8])..];
        }

        part.AddRange(content);
        IsStrange |= part.Count > Most;
        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(part);
    }

    /// <summary>Puts a table together.</summary>
    /// <returns>What is in it after its length, without the check at its end. Null as long as something is missing.</returns>
    private byte[]? Table(int place, int kind, bool isStart, ReadOnlySpan<byte> content)
    {
        if (isStart)
        {
            var from = 1 + content[0];
            _parts[place] = [];
            content = from < content.Length ? content[from..] : [];
        }
        else if (!_parts.ContainsKey(place))
        {
            return null;
        }

        var part = _parts[place];
        part.AddRange(content);
        if (part.Count < 3)
        {
            return null;
        }

        var length = ((part[1] & 0x0F) << 8) | part[2];
        return part[0] == kind && length >= 9 && part.Count >= 3 + length ? [.. part.Skip(3).Take(length - 4)] : null;
    }

    /// <summary>Where the map of the first channel is. Number zero is something else.</summary>
    private static int FirstChannel(byte[] table)
    {
        for (var at = 5; at + 4 <= table.Length; at += 4)
        {
            if (table[at] != 0 || table[at + 1] != 0)
            {
                return ((table[at + 2] & 0x1F) << 8) | table[at + 3];
            }
        }

        return -1;
    }

    private void ReadMap(byte[] map)
    {
        if (map.Length < 9)
        {
            return;
        }

        for (var at = 9 + (((map[7] & 0x0F) << 8) | map[8]); at + 5 <= map.Length;)
        {
            var (kind, place) = (map[at], ((map[at + 1] & 0x1F) << 8) | map[at + 2]);
            var end = at + 5 + (((map[at + 3] & 0x0F) << 8) | map[at + 4]);
            if (PictureKind < 0 && kind is 0x01 or 0x02 or 0x10 or Avc or Hevc or 0x42 or 0xD1 or 0xEA)
            {
                PictureKind = kind;
            }

            var more = map.AsSpan(at + 5, Math.Max(0, Math.Min(end, map.Length) - at - 5));
            switch (kind)
            {
                case Avc or Hevc when _picture < 0:
                    _picture = place;
                    break;
                case 0x01 or 0x02 or 0x10 or 0x42 or 0xD1 or 0xEA when _picture < 0:
                    IsStrange = true;
                    break;
                case 0x0F when _sound < 0:
                    (_sound, _soundKind, _soundName) = (place, SoundFacts.Kind.Aac, "aac");
                    break;
                case 0x03 or 0x04 when _sound < 0:
                    (_sound, _soundKind, _soundName) = (place, SoundFacts.Kind.Mpeg, "mp2");
                    break;
                case 0x81 or 0x87 when _sound < 0:
                case 0x06 when _sound < 0 && (Has(more, 0x6A) || Has(more, 0x7A)):
                    (_sound, _soundKind, _soundName) = (place, SoundFacts.Kind.Dolby, kind == 0x87 || Has(more, 0x7A) ? "eac3" : "ac3");
                    break;
                case 0x11 or 0x1C or 0x82 or 0x83 or 0x85 when _sound < 0:
                    IsStrange = true;
                    break;
            }

            at = end;
        }

        // Radio, or something that hides behind a kind of its own.
        IsStrange |= _picture < 0 || _sound < 0;
        _hasNames = !IsStrange;
    }

    private static bool Has(ReadOnlySpan<byte> notes, byte kind)
    {
        for (var at = 0; at + 2 <= notes.Length; at += 2 + notes[at + 1])
        {
            if (notes[at] == kind)
            {
                return true;
            }
        }

        return false;
    }
}
