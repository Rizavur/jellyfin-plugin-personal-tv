using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PersonalTv.Logins;

namespace PersonalTv.Xtream;

/// <summary>Talks to a provider.</summary>
/// <remarks>
/// Has connections of its own and not the server's, because those write every address into the log, and here the address
/// holds the password.
/// </remarks>
public sealed class XtreamClient : IDisposable
{
    private const string Agent = "PersonalTV/0.3";

    /// <summary>Providers send on to another of their servers, sometimes more than once.</summary>
    private const int MostRedirects = 5;

    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);

    /// <summary>For logins of administrators, who may have something of their own at home.</summary>
    private readonly HttpClient _anywhere;

    /// <summary>For logins that people entered for themselves. Not the same, because connections are used again.</summary>
    private readonly HttpClient _internet;

    /// <summary>Initializes a new instance of the <see cref="XtreamClient"/> class.</summary>
    public XtreamClient()
        : this(Connections(HomeNetwork.Anywhere), Connections(HomeNetwork.OnlyInternet))
    {
    }

    /// <summary>Initializes a new instance of the <see cref="XtreamClient"/> class.</summary>
    /// <param name="anywhere">Answers logins of administrators. Tests have one of their own.</param>
    /// <param name="internet">Answers logins that people entered for themselves.</param>
    internal XtreamClient(HttpMessageHandler anywhere, HttpMessageHandler internet)
    {
        _anywhere = Client(anywhere);
        _internet = Client(internet);

        static HttpClient Client(HttpMessageHandler handler)
        {
            // Streams go on for hours, so each question brings its own limit.
            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Agent);
            return client;
        }
    }

    /// <summary>Reads an address as people type it, or copy it from a mail with a whole playlist in it.</summary>
    /// <param name="text">Such as "example.com:8080" or "http://example.com/get.php?username=…".</param>
    /// <returns>Only the way to the provider, or null if it is none.</returns>
    public static Uri? ReadAddress(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var withKind = text.Contains("://", StringComparison.Ordinal) ? text : "http://" + text;
        return Uri.TryCreate(withKind, UriKind.Absolute, out var address)
            && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps)
            && address.Host.Length > 0 && address.UserInfo.Length == 0
            ? new Uri(address.GetLeftPart(UriPartial.Authority) + "/")
            : null;
    }

    /// <summary>Asks whether a login works.</summary>
    /// <param name="login">The login.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>What the provider says about it.</returns>
    public async Task<XtreamAccount> GetAccount(TvLogin login, CancellationToken cancellation) =>
        XtreamJson.Account(await Ask(login, null, cancellation).ConfigureAwait(false));

    /// <summary>Asks for the groups of channels.</summary>
    /// <param name="login">The login.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All of them, in the provider's order.</returns>
    public async Task<IReadOnlyList<XtreamGroup>> GetGroups(TvLogin login, CancellationToken cancellation) =>
        [.. XtreamJson.Groups(await Ask(login, "get_live_categories", cancellation).ConfigureAwait(false))];

    /// <summary>Asks for channels, whether they are chosen or not.</summary>
    /// <param name="login">The login.</param>
    /// <param name="group">Only those of one group, or null for all.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The channels, in the provider's order.</returns>
    public async Task<IReadOnlyList<XtreamChannel>> GetChannels(TvLogin login, string? group, CancellationToken cancellation)
    {
        var action = "get_live_streams" + (group is null ? string.Empty : "&category_id=" + Uri.EscapeDataString(group));
        return [.. XtreamJson.Channels(await Ask(login, action, cancellation).ConfigureAwait(false))];
    }

    /// <summary>Asks for the groups of films or shows.</summary>
    /// <param name="login">The login.</param>
    /// <param name="kind">Which of the two.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All of them, in the provider's order.</returns>
    public async Task<IReadOnlyList<XtreamGroup>> GetGroups(TvLogin login, TitleKind kind, CancellationToken cancellation)
    {
        var action = kind == TitleKind.Film ? "get_vod_categories" : "get_series_categories";
        return [.. XtreamJson.Groups(await Ask(login, action, cancellation).ConfigureAwait(false))];
    }

    /// <summary>Asks for all films or shows, whether they are chosen or not.</summary>
    /// <param name="login">The login.</param>
    /// <param name="kind">Which of the two.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All of them, in the provider's order.</returns>
    public async Task<IReadOnlyList<XtreamTitle>> GetTitles(TvLogin login, TitleKind kind, CancellationToken cancellation)
    {
        var action = kind == TitleKind.Film ? "get_vod_streams" : "get_series";
        return [.. XtreamJson.Titles(await Ask(login, action, cancellation).ConfigureAwait(false))];
    }

    /// <summary>Asks for the episodes of a show.</summary>
    /// <param name="login">The login.</param>
    /// <param name="show">The provider's id of the show.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All of them.</returns>
    public async Task<IReadOnlyList<XtreamEpisode>> GetEpisodes(TvLogin login, int show, CancellationToken cancellation)
    {
        var action = string.Create(CultureInfo.InvariantCulture, $"get_series_info&series_id={show}");
        return [.. XtreamJson.Episodes(await Ask(login, action, cancellation).ConfigureAwait(false))];
    }

    /// <summary>Asks for the programmes of one channel.</summary>
    /// <param name="login">The login.</param>
    /// <param name="stream">The channel.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All that the provider knows.</returns>
    public async Task<IReadOnlyList<XtreamProgramme>> GetProgrammes(TvLogin login, int stream, CancellationToken cancellation)
    {
        var action = string.Create(CultureInfo.InvariantCulture, $"get_simple_data_table&stream_id={stream}");
        return [.. XtreamJson.Programmes(await Ask(login, action, cancellation).ConfigureAwait(false))];
    }

    /// <summary>Opens the guide of all channels, which can be hundreds of megabytes.</summary>
    /// <param name="login">The login.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>XMLTV, to be closed by the caller.</returns>
    public Task<Stream> OpenGuide(TvLogin login, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        return Open(login, new Uri(login.Address, "xmltv.php?" + Proof(login)), cancellation);
    }

    /// <summary>Opens a channel.</summary>
    /// <param name="login">The login.</param>
    /// <param name="stream">The channel.</param>
    /// <param name="cancellation">Stops it, also while it plays.</param>
    /// <returns>The picture and sound as they come, to be closed by the caller.</returns>
    public Task<Stream> OpenChannel(TvLogin login, int stream, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        var way = string.Create(
            CultureInfo.InvariantCulture,
            $"live/{Uri.EscapeDataString(login.UserName)}/{Uri.EscapeDataString(login.Password)}/{stream}.ts");
        return Open(login, new Uri(login.Address, way), cancellation);
    }

    /// <summary>Opens a part of a film, an episode or something from the archive.</summary>
    /// <param name="login">The login.</param>
    /// <param name="way">Where it is, after the user name and the password. Such as "movie" and "123.mkv".</param>
    /// <param name="part">Which bytes. Null for all of it.</param>
    /// <param name="cancellation">Stops it, also while it is read.</param>
    /// <returns>The answer, which can be all of it even if only a part was asked for. To be closed by the caller.</returns>
    internal Task<HttpResponseMessage> OpenFile(TvLogin login, (string Kind, string File) way, RangeHeaderValue? part, CancellationToken cancellation)
    {
        var path = $"{way.Kind}/{Uri.EscapeDataString(login.UserName)}/{Uri.EscapeDataString(login.Password)}/{way.File}";
        return Answer(login, new Uri(login.Address, path), part, cancellation);
    }

    /// <summary>Opens a poster. The provider says where it is, so it must not lead into the home network either.</summary>
    /// <param name="login">The login.</param>
    /// <param name="address">Where it is.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The answer, to be closed by the caller.</returns>
    internal Task<HttpResponseMessage> OpenPicture(TvLogin login, Uri address, CancellationToken cancellation) =>
        Answer(login, address, null, cancellation);

    /// <inheritdoc />
    public void Dispose()
    {
        _anywhere.Dispose();
        _internet.Dispose();
    }

    private static SocketsHttpHandler Connections(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect) => new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = connect,
        // A way around would be a way into the home network.
        UseProxy = false,
        // A channel never ends, so there is nothing to wait for when it is closed. The provider may allow only one.
        MaxResponseDrainSize = 0,
        ResponseDrainTimeout = TimeSpan.Zero,
    };

    private static string Proof(TvLogin login) =>
        $"username={Uri.EscapeDataString(login.UserName)}&password={Uri.EscapeDataString(login.Password)}";

    private async Task<JsonElement> Ask(TvLogin login, string? action, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(_patience);
        var question = "player_api.php?" + Proof(login) + (action is null ? string.Empty : "&action=" + action);
        try
        {
            var answer = await Open(login, new Uri(login.Address, question), limit.Token).ConfigureAwait(false);
            await using (answer.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync<JsonElement>(answer, cancellationToken: limit.Token).ConfigureAwait(false);
            }
        }
        catch (JsonException problem)
        {
            throw new XtreamException(XtreamProblem.NotAProvider, problem);
        }
        catch (IOException problem)
        {
            throw new XtreamException(XtreamProblem.NoAnswer, problem);
        }
        catch (OperationCanceledException problem) when (!cancellation.IsCancellationRequested)
        {
            throw new XtreamException(XtreamProblem.NoAnswer, problem);
        }
    }

    private async Task<Stream> Open(TvLogin login, Uri address, CancellationToken cancellation)
    {
        var response = await Answer(login, address, null, cancellation).ConfigureAwait(false);
        try
        {
            // Closing it closes the connection too, which is what lets the next channel in where only one is allowed.
            return await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> Answer(TvLogin login, Uri address, RangeHeaderValue? part, CancellationToken cancellation)
    {
        HttpResponseMessage? response = null;
        try
        {
            var http = login.Owner is null ? _anywhere : _internet;
            for (var redirects = 0; ; redirects++)
            {
                using var question = new HttpRequestMessage(HttpMethod.Get, address);
                question.Headers.Range = part;
                response = await http.SendAsync(question, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                // Every other one was followed already. This one leads from https to http, as it is with many providers.
                if (response.StatusCode is < HttpStatusCode.MultipleChoices or >= HttpStatusCode.BadRequest
                    || response.Headers.Location is not { } next || redirects == MostRedirects)
                {
                    break;
                }

                address = new Uri(address, next);
                response.Dispose();
            }

            return response.IsSuccessStatusCode || (part is not null && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                ? response : throw new XtreamException(Meaning(response.StatusCode)) { Status = (int)response.StatusCode };
        }
        catch (HttpRequestException problem)
        {
            response?.Dispose();
            throw problem.InnerException as XtreamException ?? new XtreamException(XtreamProblem.NoAnswer, problem);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private static XtreamProblem Meaning(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => XtreamProblem.WrongLogin,
        HttpStatusCode.NotFound => XtreamProblem.NotAProvider,
        _ => XtreamProblem.NoAnswer,
    };
}
