using System;
using MediaBrowser.Model.Entities;

namespace PersonalTv.Tuner;

/// <summary>Reads what an H.265 picture is like from its "sequence parameter set" (ITU-T H.265, 7.3.2.2 and E.2.1).</summary>
internal static class HevcFacts
{
    /// <summary>Finds the set in the first moments of a picture.</summary>
    /// <param name="bytes">The picture, which begins anywhere.</param>
    /// <returns>What it says, or null if it is not there or not whole.</returns>
    public static MediaStream? Read(ReadOnlySpan<byte> bytes) =>
        PictureFacts.Part(bytes, first => (first >> 1 & 0x3F) == 33) is { Length: > 1 } set ? ReadSet(set.AsSpan(1)) : null;

    private static MediaStream? ReadSet(ReadOnlySpan<byte> written)
    {
        var bits = new BitReader(written);
        bits.Skip(4);
        var layers = bits.Bits(3);
        bits.Skip(1);
        bits.Skip(3);
        var profile = bits.Bits(5);
        bits.Skip(32);
        var (isWhole, isHalves) = (bits.Flag(), bits.Flag());
        bits.Skip(46);
        var level = bits.Bits(8);
        SkipLayers(ref bits, layers);

        bits.Short(); // Its number
        var colours = bits.Short();
        if (colours == 3)
        {
            bits.Skip(1);
        }

        var (across, down) = (bits.Short(), bits.Short());
        if (bits.Flag())
        {
            across -= (colours is 1 or 2 ? 2 : 1) * (bits.Short() + bits.Short());
            down -= (colours == 1 ? 2 : 1) * (bits.Short() + bits.Short());
        }

        var depth = 8 + bits.Short();
        bits.Short(); // The same for colours
        var counter = bits.Short() + 4;
        for (var layer = bits.Flag() ? 0 : layers; layer <= layers; layer++)
        {
            bits.Short();
            bits.Short();
            bits.Short();
        }

        if (bits.IsPastEnd || across is <= 0 or > 8192 || down is <= 0 or > 8192 || depth > 16)
        {
            return null;
        }

        var facts = new MediaStream
        {
            Type = MediaStreamType.Video,
            Codec = "hevc",
            Profile = profile switch { 1 => "Main", 2 => "Main 10", 4 => "Rext", _ => null },
            Level = level,
            Width = across,
            Height = down,
            AspectRatio = PictureFacts.ShapeOf(across, down),
            IsAnamorphic = false,
            BitDepth = depth,
            PixelFormat = PictureFacts.FormatOf(colours, depth),
            IsInterlaced = isHalves && !isWhole,
            BitRate = PictureFacts.UsualBits(across),
        };
        SkipTools(ref bits, counter);
        if (!bits.IsPastEnd && bits.Flag())
        {
            ReadShow(ref bits, facts);
        }

        return facts;
    }

    private static void SkipLayers(ref BitReader bits, int layers)
    {
        if (layers == 0)
        {
            return;
        }

        var length = 0;
        for (var layer = 0; layer < 8; layer++)
        {
            length += (bits.Flag() ? 88 : 0) + (bits.Flag() ? 8 : 0);
        }

        bits.Skip(length);
    }

    /// <summary>How it is compressed, which nobody asks for, but it stands before the rest.</summary>
    private static void SkipTools(ref BitReader bits, int counter)
    {
        for (var size = 0; size < 6; size++)
        {
            bits.Short();
        }

        if (bits.Flag() && bits.Flag())
        {
            SkipLists(ref bits);
        }

        bits.Skip(2);
        if (bits.Flag())
        {
            bits.Skip(8);
            bits.Short();
            bits.Short();
            bits.Skip(1);
        }

        var sets = bits.Short();
        var last = 0;
        for (var set = 0; set < sets && !bits.IsPastEnd; set++)
        {
            last = SkipNeighbours(ref bits, set > 0, last);
        }

        if (bits.Flag())
        {
            for (var count = bits.Short(); count > 0 && !bits.IsPastEnd; count--)
            {
                bits.Skip(counter + 1);
            }
        }

        bits.Skip(2);
    }

    /// <summary>Which pictures around it a picture is made from. A set can be described by what is different from the last.</summary>
    /// <returns>How many there are.</returns>
    private static int SkipNeighbours(ref BitReader bits, bool hasLast, int last)
    {
        var count = 0;
        if (hasLast && bits.Flag())
        {
            bits.Skip(1);
            bits.Short();
            for (var place = 0; place <= last && !bits.IsPastEnd; place++)
            {
                count += bits.Flag() || bits.Flag() ? 1 : 0;
            }

            return count;
        }

        count = bits.Short() + bits.Short();
        for (var place = 0; place < count && !bits.IsPastEnd; place++)
        {
            bits.Short();
            bits.Skip(1);
        }

        return count;
    }

    private static void SkipLists(ref BitReader bits)
    {
        for (var size = 0; size < 4; size++)
        {
            for (var list = 0; list < 6; list += size == 3 ? 3 : 1)
            {
                if (!bits.Flag())
                {
                    bits.Short();
                    continue;
                }

                for (var count = Math.Min(64, 16 << (2 * size)) + (size > 1 ? 1 : 0); count > 0; count--)
                {
                    bits.Short();
                }
            }
        }
    }

    /// <summary>Its shape, its colours and how many there are in a second.</summary>
    private static void ReadShow(ref BitReader bits, MediaStream facts)
    {
        var shape = PictureFacts.ReadShape(ref bits);
        if (bits.Flag())
        {
            bits.Skip(1);
        }

        var (primaries, transfer, matrix, isFull) = (0, 0, 0, false);
        if (bits.Flag())
        {
            bits.Skip(3);
            isFull = bits.Flag();
            if (bits.Flag())
            {
                (primaries, transfer, matrix) = (bits.Bits(8), bits.Bits(8), bits.Bits(8));
            }
        }

        if (bits.Flag())
        {
            bits.Short();
            bits.Short();
        }

        bits.Skip(3);
        if (bits.Flag())
        {
            for (var side = 0; side < 4; side++)
            {
                bits.Short();
            }
        }

        var (units, clock) = bits.Flag() ? ((uint)bits.Bits(32), (uint)bits.Bits(32)) : (0u, 0u);
        if (bits.IsPastEnd)
        {
            return;
        }

        facts.AspectRatio = PictureFacts.ShapeOf((long)facts.Width!.Value * shape.Width, (long)facts.Height!.Value * shape.Height);
        facts.IsAnamorphic = shape.Width != shape.Height;
        // Without these, a bright picture (HDR) would look pale wherever it is converted.
        facts.ColorPrimaries = primaries switch { 1 => "bt709", 9 => "bt2020", _ => null };
        facts.ColorTransfer = transfer switch { 1 => "bt709", 14 => "bt2020-10", 16 => "smpte2084", 18 => "arib-std-b67", _ => null };
        facts.ColorSpace = matrix switch { 1 => "bt709", 9 => "bt2020nc", _ => null };
        facts.ColorRange = isFull ? "pc" : "tv";
        var rate = units == 0 ? 0 : clock / (double)units;
        facts.AverageFrameRate = facts.RealFrameRate = rate is > 1 and < 200 ? (float)rate : null;
    }
}
