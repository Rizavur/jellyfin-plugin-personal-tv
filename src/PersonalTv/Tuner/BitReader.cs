using System;

namespace PersonalTv.Tuner;

/// <summary>Reads numbers of any number of bits. Behind the end, everything is zero.</summary>
internal ref struct BitReader(ReadOnlySpan<byte> bytes)
{
    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private int _place;

    /// <summary>Gets a value indicating whether more was read than there is.</summary>
    public readonly bool IsPastEnd => _place > _bytes.Length * 8;

    public int Bits(int count)
    {
        var number = 0;
        for (; count > 0; count--, _place++)
        {
            var bit = _place < _bytes.Length * 8 ? (_bytes[_place / 8] >> (7 - (_place % 8))) & 1 : 0;
            number = (number << 1) | bit;
        }

        return number;
    }

    public bool Flag() => Bits(1) == 1;

    public void Skip(int count) => _place += count;

    /// <summary>A number as H.264 writes them: small ones are short.</summary>
    public int Short()
    {
        var zeros = 0;
        while (zeros < 31 && !IsPastEnd && !Flag())
        {
            zeros++;
        }

        return (1 << zeros) - 1 + Bits(zeros);
    }

    /// <summary>The same, for numbers that can be below zero.</summary>
    public int SignedShort()
    {
        var number = Short();
        return (number & 1) == 1 ? (number + 1) / 2 : -(number / 2);
    }
}
