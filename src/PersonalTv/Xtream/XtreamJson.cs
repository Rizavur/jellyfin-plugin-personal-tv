using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace PersonalTv.Xtream;

/// <summary>
/// Reads what providers send. They all speak the same language, but none of them well: numbers come as text, lists as
/// objects or as <c>false</c>, and fields are missing. One bad channel must not cost the other ten thousand.
/// </summary>
internal static class XtreamJson
{
    public static XtreamAccount Account(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("user_info", out var info)
            || info.ValueKind != JsonValueKind.Object)
        {
            throw new XtreamException(XtreamProblem.NotAProvider);
        }

        if (Number(info, "auth") != 1)
        {
            throw new XtreamException(XtreamProblem.WrongLogin);
        }

        // "Banned", "Disabled" and "Expired" all mean that nothing will play. Some providers send nothing here.
        if (Text(info, "status") is { } status && !status.Equals("Active", StringComparison.OrdinalIgnoreCase))
        {
            throw new XtreamException(XtreamProblem.Expired);
        }

        return new XtreamAccount(
            (int)(Number(info, "max_connections") ?? 0),
            (int)(Number(info, "active_cons") ?? 0),
            Moment(info, "exp_date"),
            Number(info, "is_trial") == 1);
    }

    public static IEnumerable<XtreamGroup> Groups(JsonElement answer) =>
        from entry in Entries(answer)
        let id = Text(entry, "category_id")
        where id is not null
        select new XtreamGroup(id, Text(entry, "category_name") ?? id);

    public static IEnumerable<XtreamChannel> Channels(JsonElement answer) =>
        from entry in Entries(answer)
        let stream = Number(entry, "stream_id")
        let name = Text(entry, "name")
        where stream is > 0 and <= int.MaxValue && name is not null
        select new XtreamChannel(
            (int)stream,
            name,
            (int)Math.Clamp(Number(entry, "num") ?? 0, 0, int.MaxValue),
            Text(entry, "category_id") ?? string.Empty,
            Text(entry, "stream_icon"),
            Text(entry, "epg_channel_id"),
            Number(entry, "tv_archive") == 1 ? (int)Math.Clamp(Number(entry, "tv_archive_duration") ?? 0, 0, 365) : 0);

    public static IEnumerable<XtreamProgramme> Programmes(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("epg_listings", out var listings))
        {
            return [];
        }

        return from entry in Entries(listings)
               let start = Moment(entry, "start_timestamp")
               let end = Moment(entry, "stop_timestamp")
               let title = Encoded(entry, "title")
               where start is not null && end is not null && end > start && title is not null
               select new XtreamProgramme(start.Value, end.Value, title)
               {
                   Text = Encoded(entry, "description"),
                   WallClock = Text(entry, "start"),
               };
    }

    public static IEnumerable<XtreamTitle> Titles(JsonElement answer) =>
        from entry in Entries(answer)
        let id = Number(entry, "stream_id") ?? Number(entry, "series_id")
        let name = Text(entry, "name") ?? Text(entry, "title")
        where id is > 0 and <= int.MaxValue && name is not null
        select new XtreamTitle((int)id, name, [.. GroupsOf(entry).Distinct()])
        {
            Extension = Extension(entry),
            Year = Year(Text(entry, "year")) ?? Year(Text(entry, "releaseDate")) ?? Year(Text(entry, "release_date")),
            Tmdb = (Number(entry, "tmdb") ?? Number(entry, "tmdb_id")) is > 0 and <= int.MaxValue and var tmdb ? (int)tmdb : null,
            Picture = Text(entry, "stream_icon") ?? Text(entry, "cover"),
            Text = Text(entry, "plot"),
            Changed = Number(entry, "last_modified"),
        };

    /// <summary>They come by season, as an object or as a list, and the season is not always in the episode.</summary>
    public static IEnumerable<XtreamEpisode> Episodes(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("episodes", out var seasons))
        {
            return [];
        }

        IEnumerable<(string? Name, JsonElement Episodes)> parts = seasons.ValueKind switch
        {
            JsonValueKind.Object => seasons.EnumerateObject().Select(pair => ((string?)pair.Name, pair.Value)),
            JsonValueKind.Array => seasons.EnumerateArray().Select(list => ((string?)null, list)),
            _ => [],
        };
        return from part in parts
               from entry in Entries(part.Episodes)
               let id = Number(entry, "id")
               let season = Number(entry, "season") ?? (int.TryParse(part.Name, out var named) ? named : null)
               let number = Number(entry, "episode_num")
               let extension = Extension(entry)
               where id is > 0 and <= int.MaxValue && season is >= 0 and < 10000 && number is >= 0 and < 100000 && extension is not null
               select new XtreamEpisode((int)id, (int)season, (int)number, extension);
    }

    private static IEnumerable<string> GroupsOf(JsonElement entry)
    {
        if (Text(entry, "category_id") is { } main)
        {
            yield return main;
        }

        if (entry.TryGetProperty("category_ids", out var more) && more.ValueKind == JsonValueKind.Array)
        {
            foreach (var other in more.EnumerateArray().Where(other => other.ValueKind is JsonValueKind.Number or JsonValueKind.String))
            {
                yield return other.ToString();
            }
        }
    }

    /// <summary>It becomes part of an address and of a file name, so nothing but letters and digits gets through.</summary>
    private static string? Extension(JsonElement entry) =>
        Text(entry, "container_extension") is { Length: <= 5 } text && text.All(char.IsAsciiLetterOrDigit) ? text.ToLowerInvariant() : null;

    private static int? Year(string? text) =>
        text is { Length: >= 4 } && int.TryParse(text.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
        && year is > 1870 and < 2200 ? year : null;

    private static IEnumerable<JsonElement> Entries(JsonElement list) => list.ValueKind switch
    {
        JsonValueKind.Array => list.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object),
        JsonValueKind.Object => list.EnumerateObject().Select(pair => pair.Value).Where(entry => entry.ValueKind == JsonValueKind.Object),
        _ => [],
    };

    private static string? Text(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static long? Number(JsonElement entry, string name) =>
        long.TryParse(Text(entry, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static DateTimeOffset? Moment(JsonElement entry, string name) =>
        Number(entry, name) is > 0 and < 253402300800 and var seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    /// <summary>Titles come in Base64, but not from everyone.</summary>
    private static string? Encoded(JsonElement entry, string name)
    {
        var text = Text(entry, name);
        if (text is null)
        {
            return null;
        }

        var bytes = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, bytes, out var length))
        {
            return text;
        }

        var plain = Encoding.UTF8.GetString(bytes, 0, length).Trim();
        // A plain word such as "News" is valid Base64 too, but not of any text.
        return plain.Contains('\uFFFD', StringComparison.Ordinal) || plain.Any(letter => char.IsControl(letter) && letter is not ('\n' or '\r' or '\t'))
            ? text
            : plain.Length == 0 ? null : plain;
    }
}
