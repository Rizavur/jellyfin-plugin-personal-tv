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

    [Theory]
    [InlineData("hevc.ts")]
    [InlineData("mpeg2.ts")]
    public void LeavesEverythingElseToJellyfin(string file)
    {
        var facts = Read(File.ReadAllBytes($"channels/{file}"));

        Assert.True(facts.IsStrange);
        Assert.Null(facts.Streams);
    }

    [Fact]
    public void SurvivesNonsense()
    {
        var random = new Random(7);
        for (var round = 0; round < 60; round++)
        {
            var bytes = File.ReadAllBytes("channels/ac3.ts");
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
