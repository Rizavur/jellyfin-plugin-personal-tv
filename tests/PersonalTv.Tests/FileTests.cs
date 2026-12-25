using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using PersonalTv.Files;
using Xunit;

namespace PersonalTv.Tests;

public sealed class FileTests
{
    [Fact]
    public void OnlyLinksMadeHereWork()
    {
        using var house = new House();
        var login = Guid.NewGuid();
        var link = new Uri(house.Links.To("http://127.0.0.1:8096", login, "movie", "501.mkv"));
        var seal = link.Query["?seal=".Length..];

        Assert.Equal($"/PersonalTv/Files/{login:N}/movie/501.mkv", link.AbsolutePath);
        Assert.True(house.Links.IsReal(login, "movie", "501.mkv", seal));
        Assert.True(new FileLinks(house.Folder).IsReal(login, "movie", "501.mkv", seal), "after a restart");
        Assert.False(house.Links.IsReal(login, "movie", "502.mkv", seal));
        Assert.False(house.Links.IsReal(Guid.NewGuid(), "movie", "501.mkv", seal));
        Assert.False(house.Links.IsReal(login, "movie", "501.mkv", null));
    }

    [Theory]
    [InlineData(null, 200, 0, 6_000_000)]
    [InlineData("bytes=0-", 206, 0, 6_000_000)]
    [InlineData("bytes=100-199", 206, 100, 100)]
    [InlineData("bytes=5999000-", 206, 5_999_000, 1000)]
    [InlineData("bytes=5000000-9000000", 206, 5_000_000, 1_000_000)]
    [InlineData("bytes=-500", 206, 5_999_500, 500)]
    public async Task APlayerGetsWhatItAsksFor(string? range, int status, int from, int count)
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House();

        var (answer, bytes) = await Ask(house, provider, range);

        Assert.Equal(status, answer.StatusCode);
        Assert.Equal(count, answer.ContentLength);
        Assert.True(provider.Film.AsSpan(from, count).SequenceEqual(bytes));
        Assert.Equal(status == 206 ? $"bytes {from}-{from + count - 1}/6000000" : string.Empty, answer.Headers.ContentRange.ToString());
    }

    [Fact]
    public async Task NothingBehindTheEnd()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House();

        Assert.Equal(416, (await Ask(house, provider, "bytes=6000000-")).Answer.StatusCode);
    }

    [Fact]
    public async Task AFilmGoesOnAfterTheProviderWasBusyForAMoment()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House();
        provider.Refusals = 1;

        var (_, bytes) = await Ask(house, provider, null);

        Assert.True(provider.Film.AsSpan().SequenceEqual(bytes));
    }

    [Fact]
    public async Task AProviderMaySendOnlyWholeFiles()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House();
        provider.KnowsRanges = false;

        var (answer, bytes) = await Ask(house, provider, "bytes=0-");

        Assert.Equal(200, answer.StatusCode);
        Assert.True(provider.Film.AsSpan().SequenceEqual(bytes));
    }

    /// <summary>A player reads the end of a file while it still reads the start. A provider that allows one would refuse.</summary>
    [Fact]
    public async Task NeverUsesMoreConnectionsThanTheLoginHas()
    {
        await using var provider = await PretendProvider.Start();
        using var house = new House();

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Ask(house, provider, null)));

        Assert.Equal(1, provider.MostAtOnce);
    }

    [Fact]
    public void AppsAreToldToPlayThroughTheServer()
    {
        var ours = new MediaSourceInfo
        {
            Path = $"http://127.0.0.1:8096{FileLinks.Way}abc/movie/501.mkv?seal=secret",
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            Size = 120,
        };
        var other = new MediaSourceInfo { Path = "http://elsewhere/film.mkv", Protocol = MediaProtocol.Http, IsRemote = true, Size = 5 };
        var answer = new QueryResult<BaseItemDto>([new BaseItemDto { MediaSources = [ours, other] }, new BaseItemDto()]);

        var context = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        new SourceFilter().OnResultExecuting(new ResultExecutingContext(context, [], new ObjectResult(answer), new object()));

        Assert.Equal(("501.mkv", MediaProtocol.File, false, null), (ours.Path, ours.Protocol, ours.IsRemote, ours.Size));
        Assert.Equal(("http://elsewhere/film.mkv", MediaProtocol.Http, true, 5L), (other.Path, other.Protocol, other.IsRemote, other.Size));
    }

    private static async Task<(HttpResponse Answer, byte[] Bytes)> Ask(House house, PretendProvider provider, string? range)
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        context.Request.Headers.Range = range;
        await house.Relay.Carry(provider.Login() with { Id = _login, Connections = 1 }, "movie", "501.mkv", context);
        return (context.Response, body.ToArray());
    }

    private static readonly Guid _login = Guid.NewGuid();
}
