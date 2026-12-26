using System.Net;
using System.Net.Http.Headers;
using PersonalTv.Logins;
using PersonalTv.Xtream;
using Xunit;

namespace PersonalTv.Tests;

/// <summary>Providers are all a little different, and none follows a written rule.</summary>
public sealed class XtreamTests
{
    [Theory]
    [InlineData("example.com:8080", "http://example.com:8080/")]
    [InlineData("  https://example.com/  ", "https://example.com/")]
    [InlineData("http://example.com:80/get.php?username=u&password=p&type=m3u_plus", "http://example.com/")]
    [InlineData("ftp://example.com", null)]
    [InlineData("http://u:p@example.com", null)]
    [InlineData("two words", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ReadsAnAddress(string? text, string? address) => Assert.Equal(address, XtreamClient.ReadAddress(text)?.AbsoluteUri);

    [Fact]
    public async Task ReadsTheAccount()
    {
        await using var provider = await PretendProvider.Start();
        using var client = new XtreamClient();

        var account = await client.GetAccount(provider.Login(), default);

        Assert.Equal(new XtreamAccount(2, 1, DateTimeOffset.FromUnixTimeSeconds(1798761600), false), account);
    }

    [Fact]
    public async Task SaysWhatIsWrong()
    {
        await using var provider = await PretendProvider.Start();
        using var client = new XtreamClient();
        var login = provider.Login();

        Assert.Equal(XtreamProblem.WrongLogin, await Problem(login with { Password = "wrong" }));
        provider.Status = "Expired";
        Assert.Equal(XtreamProblem.Expired, await Problem(login));
        provider.IsDown = true;
        Assert.Equal(XtreamProblem.NoAnswer, await Problem(login));
        Assert.Equal(XtreamProblem.NotAProvider, await Problem(login with { Address = new Uri(provider.Address, "elsewhere/") }));
        // Nothing listens there.
        Assert.Equal(XtreamProblem.NoAnswer, await Problem(login with { Address = new Uri("http://127.0.0.1:9/") }));

        async Task<XtreamProblem> Problem(TvLogin tried) =>
            (await Assert.ThrowsAsync<XtreamException>(() => client.GetAccount(tried, default))).Problem;
    }

    [Fact]
    public async Task ReadsChannelsWithNumbersInQuotesAndNonsenseBetween()
    {
        await using var provider = await PretendProvider.Start();
        using var client = new XtreamClient();

        var channels = await client.GetChannels(provider.Login(), null, default);

        Assert.Equal([11, 12, 21], channels.Select(channel => channel.Stream));
        Assert.Equal([1, 2, 3], channels.Select(channel => channel.Number));
        Assert.Equal(["1", "1", "2"], channels.Select(channel => channel.Group));
        Assert.Equal(["news.uk", null, "kids.one"], channels.Select(channel => channel.GuideId));
        Assert.Null(channels[1].Logo);
    }

    [Fact]
    public async Task ReadsTheGuideOfOneChannel()
    {
        await using var provider = await PretendProvider.Start();
        using var client = new XtreamClient();

        var programme = Assert.Single(await client.GetProgrammes(provider.Login(), 11, default));

        Assert.Equal("The News", programme.Title);
        Assert.Equal("What happened", programme.Text);
        Assert.Equal(TimeSpan.FromHours(1), programme.End - programme.Start);
    }

    /// <summary>Whoever is no administrator must not make the server knock at the router.</summary>
    [Fact]
    public async Task KeepsPeopleOutOfTheHomeNetwork()
    {
        await using var provider = await PretendProvider.Start();
        using var client = new XtreamClient();
        var login = provider.Login();

        // An open connection of the administrator must not help either.
        await client.GetAccount(login, default);
        var problem = await Assert.ThrowsAsync<XtreamException>(() => client.GetAccount(login with { Owner = Guid.NewGuid() }, default));

        Assert.Equal(XtreamProblem.NotAllowed, problem.Problem);
        Assert.Single(provider.Questions);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("192.169.1.1", false)]
    [InlineData("100.100.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", true)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("fd12::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("2606:4700::1111", false)]
    public void KnowsTheHomeNetwork(string address, bool isAtHome) => Assert.Equal(isAtHome, HomeNetwork.Holds(IPAddress.Parse(address)));

    [Fact]
    public async Task NeverSaysThePassword()
    {
        using var client = new XtreamClient();
        var login = new TvLogin(Guid.NewGuid(), "TV", new Uri("http://127.0.0.1:9/"), "somebody", "secret");

        var problem = await Assert.ThrowsAsync<XtreamException>(() => client.GetAccount(login, default));

        Assert.DoesNotContain("secret", problem.ToString());
        Assert.DoesNotContain("somebody", login.ToString());
        Assert.DoesNotContain("secret", login.ToString());
    }

    /// <summary>.NET does not do this by itself, and many providers send their channels this way.</summary>
    [Fact]
    public async Task FollowsFromASafeAddressToAPlainOne()
    {
        var asked = new List<string>();
        using var web = new Answers(question =>
        {
            asked.Add($"{question.RequestUri} {question.Headers.Range}");
            var answer = new HttpResponseMessage(question.RequestUri!.Scheme == "https" ? HttpStatusCode.Found : HttpStatusCode.OK);
            answer.Headers.Location = question.RequestUri.Scheme == "https" ? new Uri("http://edge.example.com/7") : null;
            return answer;
        });
        using var client = new XtreamClient(web, web);
        var login = new TvLogin(Guid.NewGuid(), "TV", new Uri("https://example.com/"), "u", "p");

        using var answer = await client.OpenFile(login, ("movie", "1.mkv"), new RangeHeaderValue(0, 9), default);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(["https://example.com/movie/u/p/1.mkv bytes=0-9", "http://edge.example.com/7 bytes=0-9"], asked);
    }

    [Fact]
    public async Task DoesNotFollowForever()
    {
        var count = 0;
        using var web = new Answers(_ =>
        {
            count++;
            var answer = new HttpResponseMessage(HttpStatusCode.Found);
            answer.Headers.Location = new Uri("/again", UriKind.Relative);
            return answer;
        });
        using var client = new XtreamClient(web, web);

        var problem = await Assert.ThrowsAsync<XtreamException>(
            () => client.OpenChannel(new TvLogin(Guid.NewGuid(), "TV", new Uri("https://example.com/"), "u", "p"), 1, default));

        Assert.Equal(302, problem.Status);
        Assert.Equal(6, count);
    }

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
