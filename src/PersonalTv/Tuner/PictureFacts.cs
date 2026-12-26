using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Model.Entities;

namespace PersonalTv.Tuner;

/// <summary>Reads what an H.264 picture is like from its "sequence parameter set" (ITU-T H.264, 7.3.2.1.1 and E.1.1).</summary>
internal static class PictureFacts
{
    /// <summary>The shapes that have a number of their own there (table E-1).</summary>
    private static readonly (int Width, int Height)[] _shapes =
    [
        (1, 1), (1, 1), (12, 11), (10, 11), (16, 11), (40, 33), (24, 11), (20, 11), (32, 11), (80, 33), (18, 11), (15, 11), (64, 33), (160, 99),
        (4, 3), (3, 2), (2, 1),
    ];

    /// <summary>Finds the set in the first moments of a picture.</summary>
    /// <param name="bytes">The picture, which begins anywhere.</param>
    /// <returns>What it says, or null if it is not there or not whole.</returns>
    public static MediaStream? Read(ReadOnlySpan<byte> bytes) =>
        Part(bytes, first => (first & 0x1F) == 7) is { } set ? ReadSet(set) : null;

    /// <summary>Finds one part of a picture.</summary>
    /// <param name="bytes">The picture.</param>
    /// <param name="isIt">Tells by the first byte of a part whether it is the one.</param>
    /// <returns>What comes after that byte, or null if the part is not there or not whole.</returns>
    public static byte[]? Part(ReadOnlySpan<byte> bytes, Func<byte, bool> isIt)
    {
        for (var at = 0; at + 4 < bytes.Length; at++)
        {
            if (bytes[at] == 0 && bytes[at + 1] == 0 && bytes[at + 2] == 1 && isIt(bytes[at + 3]))
            {
                var rest = bytes[(at + 4)..];
                var end = rest.IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
                // Without an end, some of it may still be on its way.
                return end < 0 ? null : WithoutGuards(rest[..end]);
            }
        }

        return null;
    }

    /// <summary>What Jellyfin calls the way in which the dots are stored.</summary>
    public static string? FormatOf(int colours, int depth) =>
        colours != 1 ? null : depth == 8 ? "yuv420p" : $"yuv420p{depth.ToString(CultureInfo.InvariantCulture)}le";

    private static MediaStream? ReadSet(ReadOnlySpan<byte> written)
    {
        var bits = new BitReader(written);
        var profile = bits.Bits(8);
        var limits = bits.Bits(8);
        var level = bits.Bits(8);
        bits.Short(); // Its number
        var (depth, colours) = (8, 1);
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            colours = bits.Short();
            if (colours == 3)
            {
                bits.Skip(1);
            }

            depth = 8 + bits.Short();
            bits.Short(); // The same for colours
            bits.Skip(1);
            if (bits.Flag())
            {
                SkipLists(ref bits, colours == 3 ? 12 : 8);
            }
        }

        bits.Short(); // How frames are counted
        SkipOrder(ref bits);
        var kept = bits.Short();
        bits.Skip(1);
        var across = (bits.Short() + 1) * 16;
        var down = (bits.Short() + 1) * 16;
        var isWhole = bits.Flag();
        if (!isWhole)
        {
            down *= 2;
            bits.Skip(1);
        }

        bits.Skip(1);
        if (bits.Flag())
        {
            // Cut off in steps of two dots, because colours are stored at half the size. Twice that for half pictures.
            var (stepAcross, stepDown) = (colours is 1 or 2 ? 2 : 1, (colours == 1 ? 2 : 1) * (isWhole ? 1 : 2));
            across -= stepAcross * (bits.Short() + bits.Short());
            down -= stepDown * (bits.Short() + bits.Short());
        }

        var (shape, rate) = bits.Flag() ? ReadShow(ref bits) : ((1, 1), null);
        return bits.IsPastEnd || across is <= 0 or > 8192 || down is <= 0 or > 8192
            ? null
            : new MediaStream
            {
                Type = MediaStreamType.Video,
                Codec = "h264",
                Profile = NameOf(profile, limits),
                Level = level,
                Width = across,
                Height = down,
                AspectRatio = ShapeOf((long)across * shape.Width, (long)down * shape.Height),
                IsAnamorphic = shape.Width != shape.Height,
                BitDepth = depth,
                PixelFormat = FormatOf(colours, depth),
                RefFrames = kept,
                IsInterlaced = !isWhole,
                AverageFrameRate = rate,
                RealFrameRate = rate,
                NalLengthSize = "0",
                BitRate = UsualBits(across),
            };
    }

    /// <summary>Television does not say it. Jellyfin guesses the same, but too late to count it to the whole.</summary>
    public static int UsualBits(int width) => width switch
    {
        >= 3000 => 30_000_000,
        >= 1900 => 20_000_000,
        >= 1200 => 8_000_000,
        _ => 2_000_000,
    };

    /// <summary>What comes after the picture's size: its shape, its colours and how many there are in a second.</summary>
    private static ((int Width, int Height) Shape, float? Rate) ReadShow(ref BitReader bits)
    {
        var shape = ReadShape(ref bits);
        if (bits.Flag())
        {
            bits.Skip(1);
        }

        if (bits.Flag())
        {
            bits.Skip(4);
            if (bits.Flag())
            {
                bits.Skip(24);
            }
        }

        if (bits.Flag())
        {
            bits.Short();
            bits.Short();
        }

        if (!bits.Flag())
        {
            return (shape, null);
        }

        // In half pictures, of which two make a whole one.
        var (units, clock) = ((uint)bits.Bits(32), (uint)bits.Bits(32));
        var rate = units == 0 ? 0 : clock / (2.0 * units);
        return (shape, rate is > 1 and < 200 ? (float)rate : null);
    }

    /// <summary>The shape of one dot. Both kinds of picture write it the same way.</summary>
    public static (int Width, int Height) ReadShape(ref BitReader bits)
    {
        if (!bits.Flag())
        {
            return (1, 1);
        }

        var number = bits.Bits(8);
        var shape = number == 255 ? (bits.Bits(16), bits.Bits(16)) : number < _shapes.Length ? _shapes[number] : (1, 1);
        return shape.Item1 > 0 && shape.Item2 > 0 ? shape : (1, 1);
    }

    private static void SkipLists(ref BitReader bits, int count)
    {
        for (var list = 0; list < count; list++)
        {
            if (!bits.Flag())
            {
                continue;
            }

            var (last, next) = (8, 8);
            for (var place = 0; place < (list < 6 ? 16 : 64) && next != 0; place++)
            {
                next = (last + bits.SignedShort() + 256) % 256;
                last = next == 0 ? last : next;
            }
        }
    }

    private static void SkipOrder(ref BitReader bits)
    {
        var kind = bits.Short();
        if (kind == 0)
        {
            bits.Short();
        }
        else if (kind == 1)
        {
            bits.Skip(1);
            bits.Short();
            bits.Short();
            for (var count = bits.Short(); count > 0 && !bits.IsPastEnd; count--)
            {
                bits.Short();
            }
        }
    }

    /// <summary>A 3 after two zeros is only there so that nothing looks like a beginning.</summary>
    private static byte[] WithoutGuards(ReadOnlySpan<byte> written)
    {
        var clean = new List<byte>(written.Length);
        for (var at = 0; at < written.Length; at++)
        {
            if (at < 2 || written[at] != 3 || written[at - 1] != 0 || written[at - 2] != 0)
            {
                clean.Add(written[at]);
            }
        }

        return [.. clean];
    }

    private static string? NameOf(int profile, int limits) => profile switch
    {
        66 => (limits & 0x40) != 0 ? "Constrained Baseline" : "Baseline",
        77 => "Main",
        88 => "Extended",
        100 => "High",
        110 => "High 10",
        122 => "High 4:2:2",
        _ => null,
    };

    /// <summary>Two numbers as people say them, such as 16:9.</summary>
    public static string ShapeOf(long width, long height)
    {
        var (large, small) = (width, height);
        while (small != 0)
        {
            (large, small) = (small, large % small);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{width / large}:{height / large}");
    }
}
