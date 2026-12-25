using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PersonalTv.Logins;
using PersonalTv.Xtream;

namespace PersonalTv.Files;

/// <summary>Carries a film from the provider to whoever plays it, piece by piece.</summary>
/// <remarks>
/// Players open a film several times at once: for the picture, and for the list of places at its end. A provider that
/// allows one connection would refuse the second. So the provider is asked for one piece after the other, and those of
/// all players take turns.
/// </remarks>
/// <param name="client">Asks the provider.</param>
/// <param name="lines">Counts the connections.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class FileRelay(XtreamClient client, Lines lines, ILogger<FileRelay> logger)
{
    private const int Piece = 4 * 1024 * 1024;

    /// <summary>Quickly there. Often a player wants only the first few bytes.</summary>
    private const int FirstPiece = 512 * 1024;

    /// <summary>How long to wait for a connection. A channel does not give its own back.</summary>
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(12);

    private static readonly TimeSpan[] _pauses = [TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    /// <summary>Answers a player.</summary>
    /// <param name="login">With whose login.</param>
    /// <param name="kind">The provider's word for what it is.</param>
    /// <param name="file">What the provider calls it.</param>
    /// <param name="context">The question and the answer.</param>
    /// <returns>Ends when everything was sent, or when the player is gone.</returns>
    public async Task Carry(TvLogin login, string kind, string file, HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(context);
        var gone = context.RequestAborted;
        var wanted = Wanted(context.Request);
        var buffer = ArrayPool<byte>.Shared.Rent(Piece);
        try
        {
            if (wanted is { From: null, To: { } last })
            {
                // "The last bytes" can only be asked for by those who know how long it is.
                var any = await Read(login, (kind, file), 0, 1, buffer, gone).ConfigureAwait(false);
                wanted = any.Whole is { } length ? new RangeItemHeaderValue(Math.Max(0, length - last), null) : null;
            }

            var from = wanted?.From ?? 0;
            var first = await Read(login, (kind, file), from, FirstPiece, buffer, gone).ConfigureAwait(false);
            if (first.Whole is not { } whole)
            {
                await CarryWhole(login, (kind, file), context).ConfigureAwait(false);
                return;
            }

            var end = Math.Min(wanted?.To ?? long.MaxValue, whole - 1);
            if (from > end)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes */{whole}");
                return;
            }

            Begin(context.Response, file, end - from + 1);
            context.Response.Headers.AcceptRanges = "bytes";
            if (wanted is not null)
            {
                context.Response.StatusCode = StatusCodes.Status206PartialContent;
                context.Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes {from}-{end}/{whole}");
            }

            for (var count = first.Count; from <= end;)
            {
                var send = (int)Math.Min(count, end - from + 1);
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, send), gone).ConfigureAwait(false);
                from += send;
                if (from <= end)
                {
                    count = (await Read(login, (kind, file), from, (int)Math.Min(Piece, end - from + 1), buffer, gone).ConfigureAwait(false)).Count;
                }
            }
        }
        catch (Exception) when (gone.IsCancellationRequested)
        {
            // Players leave without a word whenever somebody jumps to another place.
        }
        catch (XtreamException problem)
        {
            LogFailed(login, kind, problem.Problem);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            context.Response.StatusCode = problem.Problem == XtreamProblem.NotAProvider ? StatusCodes.Status404NotFound : StatusCodes.Status503ServiceUnavailable;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static RangeItemHeaderValue? Wanted(HttpRequest request) =>
        RangeHeaderValue.TryParse(request.Headers.Range, out var range) && range is { Unit: "bytes", Ranges.Count: 1 }
            ? System.Linq.Enumerable.First(range.Ranges) : null;

    private static void Begin(HttpResponse response, string file, long? length)
    {
        response.ContentType = Path.GetExtension(file) switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".mkv" => "video/x-matroska",
            ".ts" => "video/mp2t",
            ".avi" => "video/x-msvideo",
            _ => "application/octet-stream",
        };
        response.ContentLength = length;
    }

    /// <summary>Reads one piece. Tries again if the provider hangs up, which they often do in the middle of a film.</summary>
    /// <returns>How many bytes there are, and how long the whole file is. Null if the provider gives only all of it.</returns>
    private async Task<(int Count, long? Whole)> Read(
        TvLogin login, (string Kind, string File) way, long from, int count, byte[] buffer, CancellationToken cancellation)
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                using var line = await lines.Take(login, _patience, cancellation).ConfigureAwait(false)
                    ?? throw new XtreamException(XtreamProblem.NoAnswer);
                using var answer = await client.OpenFile(login, way, new RangeHeaderValue(from, from + count - 1), cancellation).ConfigureAwait(false);
                if (answer.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // Behind the end. Players do that with a file that has become shorter.
                    return (0, Math.Min(from, answer.Content.Headers.ContentRange?.Length ?? from));
                }

                if (answer.StatusCode != HttpStatusCode.PartialContent || answer.Content.Headers.ContentRange is not { Length: { } whole, From: var start }
                    || start != from)
                {
                    return (0, null);
                }

                var stream = await answer.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    var expected = (int)Math.Min(count, whole - from);
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, expected), cancellation).ConfigureAwait(false);
                    return (expected, whole);
                }
            }
            catch (Exception problem) when (problem is IOException or HttpRequestException || problem is XtreamException { Problem: XtreamProblem.NoAnswer })
            {
                if (cancellation.IsCancellationRequested || tries == _pauses.Length)
                {
                    throw problem as XtreamException ?? new XtreamException(XtreamProblem.NoAnswer, problem);
                }

                await Task.Delay(_pauses[tries], cancellation).ConfigureAwait(false);
            }
        }
    }

    /// <summary>For providers that cannot give a part. Then nobody can jump, but it plays.</summary>
    private async Task CarryWhole(TvLogin login, (string Kind, string File) way, HttpContext context)
    {
        using var line = await lines.Take(login, _patience, context.RequestAborted).ConfigureAwait(false)
            ?? throw new XtreamException(XtreamProblem.NoAnswer);
        using var answer = await client.OpenFile(login, way, null, context.RequestAborted).ConfigureAwait(false);
        Begin(context.Response, way.File, answer.Content.Headers.ContentLength);
        context.Response.Headers.AcceptRanges = "none";
        await answer.Content.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: something could not be played ({Kind}, {Problem})")]
    private partial void LogFailed(TvLogin login, string kind, XtreamProblem problem);
}
