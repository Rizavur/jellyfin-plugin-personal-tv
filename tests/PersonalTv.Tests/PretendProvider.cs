using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PersonalTv.Logins;
using PersonalTv.Tuner;

namespace PersonalTv.Tests;

/// <summary>A provider on this computer, with a login "mia" / "p@ss/word" and two groups of channels.</summary>
internal sealed class PretendProvider : IAsyncDisposable
{
    public const string UserName = "mia";
    public const string Password = "p@ss/word";

    private readonly WebApplication _app;
    private int _watching;

    private PretendProvider(WebApplication app) => _app = app;

    public Uri Address => new(_app.Urls.First() + "/");

    /// <summary>Everything that was asked, such as "get_live_streams".</summary>
    public ConcurrentQueue<string> Questions { get; } = new();

    public string Status { get; set; } = "Active";

    public bool IsDown { get; set; }

    public bool HasWholeGuide { get; set; } = true;

    public string Guide { get; set; } = "<tv></tv>";

    public string Channels { get; set; } = """
        [{"num":1,"name":"UK: News","stream_type":"live","stream_id":11,"stream_icon":"http://logo/11.png","epg_channel_id":"news.uk","category_id":"1","tv_archive":1,"tv_archive_duration":"7"},
         {"num":"2","name":"UK: Sports","stream_id":"12","stream_icon":"","epg_channel_id":null,"category_id":"1","tv_archive":0},
         {"num":3,"name":"Kids One","stream_id":21,"category_id":2,"epg_channel_id":"kids.one"},
         {"num":4,"name":null,"stream_id":22},
         "nonsense"]
        """;

    public string Films { get; set; } = """
        [{"num":1,"name":"EN - Dune (2021) [4K]","stream_id":501,"container_extension":"mkv","category_id":"5","tmdb":"438631","stream_icon":"http://posters/501.jpg"},
         {"num":2,"name":"Dune (2021)","stream_id":"502","container_extension":"mp4","category_id":"5","category_ids":[5,6]},
         {"num":3,"name":"A Quiet House","stream_id":503,"container_extension":"mp4","category_id":"6"}]
        """;

    public string Shows { get; set; } = """
        [{"num":1,"name":"The Lake (2020)","series_id":70,"category_id":"8","last_modified":"1798000000","plot":"A lake.","cover":""},
         {"num":2,"name":"Nobody Home","series_id":71,"category_id":"8"}]
        """;

    public string Episodes { get; set; } = """
        {"seasons":[],"info":{"name":"The Lake"},"episodes":{
          "1":[{"id":"900","episode_num":1,"title":"The Lake - S01E01","container_extension":"mkv","season":1},{"id":"901","episode_num":"2","container_extension":"mkv","season":1}],
          "2":[{"id":"910","episode_num":1,"container_extension":"mp4"}]}}
        """;

    /// <summary>What is in every film.</summary>
    public byte[] Film { get; set; } = [.. Enumerable.Range(0, 6_000_000).Select(number => (byte)(number / 251))];

    /// <summary>Some providers send only whole files.</summary>
    public bool KnowsRanges { get; set; } = true;

    /// <summary>How many of the next pieces are refused.</summary>
    public int Refusals { get; set; }

    /// <summary>The most pieces that were ever asked for at the same time.</summary>
    public int MostAtOnce { get; private set; }

    /// <summary>How many connections are open to channels.</summary>
    public int Watching => Volatile.Read(ref _watching);

    /// <summary>After how many packets a channel hangs up. Null never does.</summary>
    public int? PacketsUntilHangUp { get; set; }

    /// <summary>What a channel shows, over and over. Null for packets with numbers, which show nothing.</summary>
    public byte[]? Video { get; set; }

    public static async Task<PretendProvider> Start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var provider = new PretendProvider(builder.Build());
        provider.Listen();
        await provider._app.StartAsync();
        return provider;
    }

    /// <summary>A login with everything chosen.</summary>
    public TvLogin Login(params Guid[] viewers) => new(Guid.NewGuid(), "Mia's TV", Address, UserName, Password)
    {
        Viewers = viewers,
        Choice = new ChannelChoice { Groups = new Dictionary<string, IReadOnlyList<int>> { ["1"] = [], ["2"] = [] } },
    };

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private void Listen()
    {
        _app.MapGet("/player_api.php", (string username, string password, string? action, string? stream_id, string? category_id, string? series_id) =>
        {
            Questions.Enqueue(action ?? "account");
            if (IsDown)
            {
                return Results.StatusCode(503);
            }

            if (username != UserName || password != Password)
            {
                return Json("""{"user_info":{"auth":0}}""");
            }

            return Json(action switch
            {
                null => $$$"""{"user_info":{"auth":1,"status":"{{{Status}}}","exp_date":"1798761600","is_trial":"0","active_cons":"1","max_connections":"2"},"server_info":{}}""",
                "get_live_categories" => """[{"category_id":"1","category_name":"UK","parent_id":0},{"category_id":2,"category_name":"Kids"},{"category_id":"3","category_name":"Empty"}]""",
                "get_live_streams" => category_id is null or "1" ? Channels : "[]",
                "get_simple_data_table" when stream_id == "11" => $$"""
                    {"epg_listings":[{"title":"{{Base64("The News")}}","description":"{{Base64("What happened")}}","start":"2026-12-25 13:00:00","start_timestamp":"1798200000","stop_timestamp":"1798203600"}]}
                    """,
                "get_vod_categories" => """[{"category_id":"5","category_name":"New"},{"category_id":"6","category_name":"Old"}]""",
                "get_vod_streams" => Films,
                "get_series_categories" => """[{"category_id":"8","category_name":"Drama"}]""",
                "get_series" => Shows,
                "get_series_info" => series_id is "70" ? Episodes : "[]",
                _ => "[]",
            });
        });
        _app.MapGet("/movie/{user}/{password}/{file}", SendFile);
        _app.MapGet("/series/{user}/{password}/{file}", SendFile);
        _app.MapGet("/timeshift/{user}/{password}/{minutes}/{start}/{file}", SendFile);
        _app.MapGet("/xmltv.php", (string username, string password) =>
        {
            Questions.Enqueue("guide");
            return IsDown ? Results.StatusCode(503) : HasWholeGuide ? Results.Text(Guide, "text/xml") : Results.NotFound();
        });
        _app.MapGet("/live/{user}/{password}/{file}", Watch);

        static IResult Json(string text) => Results.Text(text, "application/json");
        static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    private async Task SendFile(HttpContext context)
    {
        Questions.Enqueue(Uri.UnescapeDataString(context.Request.Path));
        if (Refusals > 0)
        {
            Refusals--;
            context.Response.StatusCode = 503;
            return;
        }

        MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _watching));
        await Results.Bytes(Film, "video/mp4", enableRangeProcessing: KnowsRanges).ExecuteAsync(context);
        Interlocked.Decrement(ref _watching);
    }

    /// <summary>Sends numbered packets, as fast as they are taken.</summary>
    private async Task Watch(HttpContext context, string user, string password, string file)
    {
        // Routing leaves an escaped slash as it is.
        if (user != UserName || Uri.UnescapeDataString(password) != Password || file is not ("11.ts" or "12.ts"))
        {
            context.Response.StatusCode = 404;
            return;
        }

        Interlocked.Increment(ref _watching);
        try
        {
            context.Response.ContentType = "video/mp2t";
            while (Video is { } video)
            {
                await context.Response.Body.WriteAsync(video, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                await Task.Delay(100, context.RequestAborted);
            }

            for (var number = 0; number != PacketsUntilHangUp; number++)
            {
                await context.Response.Body.WriteAsync(Packet(number), context.RequestAborted);
                if (number % 200 == 0)
                {
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    await Task.Delay(1, context.RequestAborted);
                }
            }
        }
        catch (Exception end) when (end is OperationCanceledException or IOException)
        {
            // Whoever watched is gone.
        }
        finally
        {
            Interlocked.Decrement(ref _watching);
        }
    }

    public static byte[] Packet(int number)
    {
        var packet = new byte[LiveBuffer.Packet];
        packet[0] = 0x47;
        Encoding.ASCII.GetBytes(number.ToString("D8", CultureInfo.InvariantCulture)).CopyTo(packet, 1);
        return packet;
    }
}
