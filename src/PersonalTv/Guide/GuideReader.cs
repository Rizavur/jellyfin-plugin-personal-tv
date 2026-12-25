using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using PersonalTv.Xtream;

namespace PersonalTv.Guide;

/// <summary>
/// Reads XMLTV, the format all television guides have in common, piece by piece. A provider's guide names tens of
/// thousands of channels, and only the chosen ones are kept.
/// </summary>
internal static class GuideReader
{
    private static readonly string[] _timeFormats = ["yyyyMMddHHmmss zzz", "yyyyMMddHHmm zzz", "yyyyMMddHHmmss", "yyyyMMddHHmm"];

    /// <summary>Reads the programmes of some channels.</summary>
    /// <param name="guide">The file.</param>
    /// <param name="channels">What they are called in the guide.</param>
    /// <param name="from">Leaves out what has ended by then.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>For each channel its programmes in order. One that is cut off in the middle gives what came before.</returns>
    public static async Task<Dictionary<string, List<XtreamProgramme>>> Read(
        Stream guide,
        IEnumerable<string> channels,
        DateTimeOffset from,
        CancellationToken cancellation)
    {
        var found = new Dictionary<string, List<XtreamProgramme>>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in channels)
        {
            found.TryAdd(channel, []);
        }

        var settings = new XmlReaderSettings
        {
            Async = true,
            CheckCharacters = false,
            // Nearly every guide names a description of the format, which is not needed and must not be fetched.
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };
        using var reader = XmlReader.Create(guide, settings);
        try
        {
            await reader.MoveToContentAsync().ConfigureAwait(false);
            if (reader.LocalName != "tv")
            {
                throw new XtreamException(XtreamProblem.NotAProvider);
            }

            await reader.ReadAsync().ConfigureAwait(false);
            while (!reader.EOF)
            {
                cancellation.ThrowIfCancellationRequested();
                if (reader.NodeType != XmlNodeType.Element)
                {
                    await reader.ReadAsync().ConfigureAwait(false);
                }
                else if (reader.LocalName == "programme" && reader.GetAttribute("channel") is { } channel
                    && found.TryGetValue(channel.Trim(), out var list)
                    && Time(reader.GetAttribute("start")) is { } start && Time(reader.GetAttribute("stop")) is { } end
                    && end > start && end > from)
                {
                    if (await Programme(reader, start, end).ConfigureAwait(false) is { } programme)
                    {
                        list.Add(programme);
                    }
                }
                else
                {
                    // Goes on to the next one without making anything of it.
                    await reader.SkipAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception problem) when (problem is XmlException or IOException && found.Values.Any(list => list.Count > 0))
        {
            // Many providers cut it off, or put a letter in that does not belong there. Half a guide is better than none.
        }
        catch (XmlException problem)
        {
            throw new XtreamException(XtreamProblem.NotAProvider, problem);
        }
        catch (IOException problem)
        {
            throw new XtreamException(XtreamProblem.NoAnswer, problem);
        }

        foreach (var list in found.Values)
        {
            list.Sort((one, other) => one.Start.CompareTo(other.Start));
        }

        return found;
    }

    /// <summary>Reads a time such as "20261225110000 +0100". Without a zone it is in UTC.</summary>
    internal static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParseExact(
            text?.Trim(),
            _timeFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AllowInnerWhite,
            out var time) ? time : null;

    /// <summary>Reads "1.4.0/1", which counts from zero and means season 2, episode 5.</summary>
    internal static (int? Season, int? Number) Place(string text)
    {
        var parts = text.Split('.');
        return (Counted(parts.ElementAtOrDefault(0)), Counted(parts.ElementAtOrDefault(1)));

        static int? Counted(string? part) =>
            int.TryParse(part?.Split('/')[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number + 1 : null;
    }

    private static async Task<XtreamProgramme?> Programme(XmlReader reader, DateTimeOffset start, DateTimeOffset end)
    {
        var programme = new XtreamProgramme(start, end, string.Empty);
        var kinds = new List<string>();
        if (reader.IsEmptyElement)
        {
            await reader.ReadAsync().ConfigureAwait(false);
            return null;
        }

        await reader.ReadAsync().ConfigureAwait(false);
        while (reader.NodeType is not XmlNodeType.EndElement && !reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                await reader.ReadAsync().ConfigureAwait(false);
                continue;
            }

            switch (reader.LocalName)
            {
                // The first one is in the language of the channel.
                case "title" when programme.Title.Length == 0:
                    programme = programme with { Title = await Words(reader).ConfigureAwait(false) ?? string.Empty };
                    break;
                case "sub-title" when programme.Episode is null:
                    programme = programme with { Episode = await Words(reader).ConfigureAwait(false) };
                    break;
                case "desc" when programme.Text is null:
                    programme = programme with { Text = await Words(reader).ConfigureAwait(false) };
                    break;
                case "category":
                    if (await Words(reader).ConfigureAwait(false) is { } kind)
                    {
                        kinds.Add(kind);
                    }

                    break;
                case "icon" when programme.Picture is null:
                    programme = programme with { Picture = reader.GetAttribute("src") };
                    await reader.SkipAsync().ConfigureAwait(false);
                    break;
                case "episode-num" when reader.GetAttribute("system") == "xmltv_ns":
                    var place = Place(await Words(reader).ConfigureAwait(false) ?? string.Empty);
                    programme = programme with { Season = place.Season, Number = place.Number };
                    break;
                case "previously-shown":
                    programme = programme with { IsRepeat = true };
                    await reader.SkipAsync().ConfigureAwait(false);
                    break;
                default:
                    await reader.SkipAsync().ConfigureAwait(false);
                    break;
            }
        }

        await reader.ReadAsync().ConfigureAwait(false);
        return programme.Title.Length == 0 ? null : programme with { Kinds = [.. kinds] };
    }

    private static async Task<string?> Words(XmlReader reader)
    {
        var text = (await reader.ReadElementContentAsStringAsync().ConfigureAwait(false)).Trim();
        return text.Length == 0 ? null : text;
    }
}
