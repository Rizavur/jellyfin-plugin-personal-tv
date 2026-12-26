using PersonalTv.Tuner;
using Xunit;

namespace PersonalTv.Tests;

/// <summary>What the program says that Jellyfin would ask, was looked up with ffprobe.</summary>
public sealed class ChannelFactsTests
{
    [Theory]
    [InlineData("aac.ts", "h264 High 11 320x180 16:9 yuv420p 25 whole", "aac LC 48000 2")]
    [InlineData("ac3.ts", "h264 Main 13 352x288 16:9 yuv420p 25 halves", "ac3  48000 6")]
    [InlineData("eac3.ts", "h264 High 10 12 320x176 20:11 yuv420p10le 50 whole", "eac3  48000 6")]
    [InlineData("mp2.ts", "h264 Constrained Baseline 11 320x240 4:3 yuv420p 29.97 whole", "mp2  44100 1")]
    [InlineData("hevc.ts", "hevc Main 60 320x176 20:11 yuv420p 25 whole", "aac LC 48000 1")]
    [InlineData("hevc10.ts", "hevc Main 10 60 320x180 16:9 yuv420p10le 50 whole", "ac3  48000 2")]
    [InlineData("hevc-hlg.ts", "hevc Main 60 352x288 16:9 yuv420p 25 whole", "aac LC 48000 1")]
    [InlineData("mp3.ts", "h264 High 11 320x180 16:9 yuv420p 25 whole", "mp3  32000 2")]
    public void ReadsPictureAndSound(string file, string picture, string sound)
    {
        var bytes = File.ReadAllBytes($"channels/{file}");

        // From its beginning, and from somewhere in the middle, in pieces that end anywhere.
        foreach (var start in new[] { 0, (bytes.Length / 3) + 77 })
        {
            var facts = Read(bytes[start..]);

            var streams = Assert.IsAssignableFrom<IReadOnlyList<MediaBrowser.Model.Entities.MediaStream>>(facts.Streams);
            var (seen, heard) = (streams[0], streams[1]);
            FormattableString asText = $"{seen.Codec} {seen.Profile} {seen.Level} {seen.Width}x{seen.Height} {seen.AspectRatio} {seen.PixelFormat} {seen.RealFrameRate:0.##} {(seen.IsInterlaced ? "halves" : "whole")}";
            Assert.Equal(picture, FormattableString.Invariant(asText));
            Assert.Equal(sound, $"{heard.Codec} {heard.Profile} {heard.SampleRate} {heard.Channels}");
            Assert.Equal(2_000_000, seen.BitRate);
            Assert.True(heard.BitRate is > 20_000 and < 700_000);
            Assert.All(streams, stream => Assert.Equal(-1, stream.Index));
        }
    }

    /// <summary>Without its colours, a bright picture would look pale wherever it is converted.</summary>
    [Theory]
    [InlineData("hevc.ts", null, null, null)]
    [InlineData("hevc10.ts", "bt2020", "smpte2084", "bt2020nc")]
    [InlineData("hevc-hlg.ts", "bt2020", "arib-std-b67", "bt2020nc")]
    public void ReadsColours(string file, string? primaries, string? transfer, string? matrix)
    {
        var seen = Read(File.ReadAllBytes($"channels/{file}")).Streams![0];

        Assert.Equal((primaries, transfer, matrix, "tv"), (seen.ColorPrimaries, seen.ColorTransfer, seen.ColorSpace, seen.ColorRange));
    }

    [Fact]
    public void LeavesEverythingElseToJellyfin()
    {
        var facts = Read(File.ReadAllBytes("channels/mpeg2.ts"));

        Assert.True(facts.IsStrange);
        Assert.Null(facts.Streams);
        Assert.Null(facts.SoFar);
    }

    /// <summary>What the picture is like comes with a whole picture only, and that can be seconds away.</summary>
    [Theory]
    [InlineData("eac3.ts", "h264", "eac3")]
    [InlineData("hevc10.ts", "hevc", "ac3")]
    [InlineData("mp2.ts", "h264", "mp2")]
    public void KnowsTheNamesBeforeTheRest(string file, string picture, string sound)
    {
        var facts = Read(File.ReadAllBytes($"channels/{file}")[..(4 * LiveBuffer.Packet)]);

        Assert.Null(facts.Streams);
        Assert.Equal([picture, sound], facts.SoFar!.Select(stream => stream.Codec));
    }

    [Fact]
    public void SurvivesNonsense()
    {
        var random = new Random(7);
        for (var round = 0; round < 60; round++)
        {
            var bytes = File.ReadAllBytes(round % 2 == 0 ? "channels/ac3.ts" : "channels/hevc10.ts");
            for (var count = 0; count < 400; count++)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            Read(bytes);
        }

        var noise = new byte[2 * 1024 * 1024];
        random.NextBytes(noise);
        Assert.True(Read(noise).IsStrange);
    }

    private static ChannelFacts Read(byte[] bytes)
    {
        var facts = new ChannelFacts();
        for (var at = 0; at < bytes.Length; at += 1000)
        {
            facts.Add(bytes.AsSpan(at, Math.Min(1000, bytes.Length - at)));
        }

        return facts;
    }
}
