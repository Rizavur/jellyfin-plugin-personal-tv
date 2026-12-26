using System;
using MediaBrowser.Model.Entities;

namespace PersonalTv.Tuner;

/// <summary>Reads what a sound is like from the first lines of its frames.</summary>
internal static class SoundFacts
{
    private static readonly int[] _aacRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
    private static readonly int[] _mpegRates = [44100, 48000, 32000];
    private static readonly int[] _layer2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
    private static readonly int[] _layer3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] _layer2Half = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] _dolbyRates = [48000, 44100, 32000];
    private static readonly int[] _dolbyBits = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640];
    private static readonly int[] _dolbyBlocks = [1, 2, 3, 6];
    private static readonly int[] _dolbyChannels = [2, 1, 2, 3, 3, 4, 4, 5];

    /// <summary>A sound that this can read.</summary>
    public enum Kind
    {
        /// <summary>AAC, as European television sends it.</summary>
        Aac,

        /// <summary>MPEG layer 2 or 3.</summary>
        Mpeg,

        /// <summary>Dolby Digital, also Plus.</summary>
        Dolby,
    }

    /// <summary>Finds the first frame.</summary>
    /// <param name="kind">Which sound it should be.</param>
    /// <param name="bytes">The sound, which begins anywhere.</param>
    /// <returns>What it says about itself, or null if it is not there.</returns>
    public static MediaStream? Read(Kind kind, ReadOnlySpan<byte> bytes)
    {
        for (var at = 0; at + 8 < bytes.Length; at++)
        {
            var rest = bytes[at..];
            var (sound, length) = kind switch
            {
                Kind.Aac when rest[0] == 0xFF && (rest[1] & 0xF6) == 0xF0 => Aac(rest),
                Kind.Mpeg when rest[0] == 0xFF && (rest[1] & 0xE0) == 0xE0 => Mpeg(rest),
                Kind.Dolby when rest[0] == 0x0B && rest[1] == 0x77 => Dolby(rest),
                _ => default,
            };
            // Two bytes can look like a beginning by accident, but not again exactly where the next frame has to be.
            if (sound is not null && at + length + 1 < bytes.Length && bytes[at + length] == rest[0] && bytes[at + length + 1] == rest[1])
            {
                return sound;
            }
        }

        return null;
    }

    private static (MediaStream? Sound, int Length) Aac(ReadOnlySpan<byte> frame)
    {
        var bits = new BitReader(frame);
        bits.Skip(16);
        var profile = bits.Bits(2);
        var rate = bits.Bits(4);
        bits.Skip(1);
        var channels = bits.Bits(3);
        bits.Skip(4);
        var length = bits.Bits(13);
        // How many there are can also be said later, in a way that is not read here.
        return rate >= _aacRates.Length || channels == 0 || length < 8
            ? default
            : (Sound("aac", profile == 1 ? "LC" : null, _aacRates[rate], channels == 7 ? 8 : channels, length * 8 * (_aacRates[rate] / 1024.0)), length);
    }

    private static (MediaStream? Sound, int Length) Mpeg(ReadOnlySpan<byte> frame)
    {
        var (version, layer) = ((frame[1] >> 3) & 3, (frame[1] >> 1) & 3);
        var (bitRate, rate, padding) = (frame[2] >> 4, (frame[2] >> 2) & 3, (frame[2] >> 1) & 1);
        if (version is 0 or 1 || layer is 0 or 3 || bitRate is 0 or 15 || rate == 3)
        {
            return default;
        }

        var isHalf = version == 2;
        var speed = _mpegRates[rate] / (isHalf ? 2 : 1);
        var kilobits = (isHalf ? _layer2Half : layer == 2 ? _layer2 : _layer3)[bitRate];
        var length = ((layer == 1 && isHalf ? 72 : 144) * kilobits * 1000 / speed) + padding;
        return (Sound(layer == 2 ? "mp2" : "mp3", null, speed, frame[3] >> 6 == 3 ? 1 : 2, kilobits * 1000), length);
    }

    private static (MediaStream? Sound, int Length) Dolby(ReadOnlySpan<byte> frame)
    {
        var version = frame[5] >> 3;
        if (version is > 10 and <= 16)
        {
            var bits = new BitReader(frame);
            bits.Skip(16);
            var kind = bits.Bits(2);
            bits.Skip(3);
            var length = (bits.Bits(11) + 1) * 2;
            var (rate, blocks) = (bits.Bits(2), bits.Bits(2));
            var channels = _dolbyChannels[bits.Bits(3)] + bits.Bits(1);
            return rate == 3 || kind == 1
                ? default
                : (Sound("eac3", null, _dolbyRates[rate], channels, length * 8.0 * _dolbyRates[rate] / (_dolbyBlocks[blocks] * 256)), length);
        }

        var (speed, size) = (frame[4] >> 6, frame[4] & 0x3F);
        if (version > 10 || speed == 3 || size / 2 >= _dolbyBits.Length)
        {
            return default;
        }

        var kilobits = _dolbyBits[size / 2];
        var words = speed switch { 0 => kilobits * 2, 1 => (kilobits * 320 / 147) + (size & 1), _ => kilobits * 3 };
        var mode = frame[6] >> 5;
        var place = new BitReader(frame[6..]);
        place.Skip(3);
        place.Skip(((mode & 1) != 0 && mode != 1 ? 2 : 0) + ((mode & 4) != 0 ? 2 : 0) + (mode == 2 ? 2 : 0));
        return (Sound("ac3", null, _dolbyRates[speed], _dolbyChannels[mode] + place.Bits(1), kilobits * 1000), words * 2);
    }

    private static MediaStream Sound(string codec, string? profile, int rate, int channels, double bits) => new()
    {
        Type = MediaStreamType.Audio,
        Codec = codec,
        Profile = profile,
        SampleRate = rate,
        Channels = channels,
        ChannelLayout = channels switch { 1 => "mono", 2 => "stereo", 6 => "5.1", 8 => "7.1", _ => null },
        BitRate = (int)bits,
    };
}
