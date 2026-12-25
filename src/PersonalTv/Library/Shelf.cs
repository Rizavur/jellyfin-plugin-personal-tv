using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using PersonalTv.Xtream;

namespace PersonalTv.Library;

/// <summary>
/// The files of one library: one for each film or episode, named so that Jellyfin understands them, with only a link
/// inside.
/// </summary>
internal sealed class Shelf
{
    /// <summary>Jellyfin leaves out a folder with nothing in it, even if something is put there later.</summary>
    private const string About = "about.txt";

    private const string Index = "index.json";

    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _kept = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _titles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the content of each file by its path.</summary>
    public IReadOnlyDictionary<string, string> Files => _files;

    /// <summary>Makes a library of films. The same film in two qualities becomes one film with two versions.</summary>
    /// <param name="films">The films.</param>
    /// <param name="link">What to write into the file of a film.</param>
    /// <returns>The library, not written yet.</returns>
    public static Shelf OfFilms(IEnumerable<XtreamTitle> films, Func<XtreamTitle, string> link)
    {
        var shelf = new Shelf();
        foreach (var film in films.Select(film => (Film: film, Name: TitleName.Of(film))).GroupBy(film => FolderOf(film.Name), StringComparer.OrdinalIgnoreCase))
        {
            var versions = film.DistinctBy(version => version.Film.Id).ToList();
            var folder = versions.Select(version => version.Film.Tmdb).FirstOrDefault(tmdb => tmdb is not null) is { } known
                ? $"{film.Key} [tmdbid-{known}]" : film.Key;
            shelf._titles[folder] = versions[0].Film.Id;
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (version, name) in versions)
            {
                var label = name.Label.Length > 0 && labels.Add(name.Label)
                    ? name.Label : version.Id.ToString(CultureInfo.InvariantCulture);
                var file = versions.Count == 1 ? folder : $"{folder} - {Safe(label)}";
                shelf._files[Path.Combine(folder, file + ".strm")] = link(version);
            }
        }

        return shelf;
    }

    /// <summary>Makes a library of shows.</summary>
    /// <param name="shows">The shows with their episodes, or with null if those are not known right now.</param>
    /// <param name="link">What to write into the file of an episode.</param>
    /// <returns>The library, not written yet.</returns>
    public static Shelf OfShows(
        IEnumerable<(XtreamTitle Show, IReadOnlyList<XtreamEpisode>? Episodes)> shows,
        Func<XtreamEpisode, string> link)
    {
        var shelf = new Shelf();
        foreach (var (show, episodes) in shows)
        {
            var name = TitleName.Of(show);
            var plain = FolderOf(name);
            var folder = show.Tmdb is { } known ? $"{plain} [tmdbid-{known}]" : plain;
            if (shelf._titles.ContainsKey(folder))
            {
                // The same show in another language. Its episodes are others, so it stays a show of its own.
                folder = $"{plain} {Safe(name.Label.Length > 0 ? name.Label : show.Id.ToString(CultureInfo.InvariantCulture))}";
            }

            shelf._titles.TryAdd(folder, show.Id);
            if (episodes is null)
            {
                shelf._kept.Add(folder);
                continue;
            }

            foreach (var episode in episodes)
            {
                var number = string.Create(CultureInfo.InvariantCulture, $"S{episode.Season:00}E{episode.Number:00}");
                var season = string.Create(CultureInfo.InvariantCulture, $"Season {episode.Season:00}");
                shelf._files.TryAdd(Path.Combine(folder, season, $"{Safe(name.Title)} {number}.strm"), link(episode));
            }
        }

        return shelf;
    }

    /// <summary>Which film or show of the provider a folder stands for.</summary>
    /// <param name="place">Where the library is.</param>
    /// <returns>The provider's ids by the name of the folder.</returns>
    public static IReadOnlyDictionary<string, int> TitlesIn(string place)
    {
        var path = Path.Combine(place, Index);
        return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllBytes(path)) ?? [] : [];
    }

    /// <summary>Makes the folder, if it is not there.</summary>
    /// <param name="place">Where the library is.</param>
    public static void Prepare(string place)
    {
        Directory.CreateDirectory(place);
        var about = Path.Combine(place, About);
        if (!File.Exists(about))
        {
            File.WriteAllText(about, "The plugin Personal TV keeps this folder. Whatever is changed here is undone.\n");
        }
    }

    /// <summary>Makes what is on the disk match this. Touches only what is different.</summary>
    /// <param name="place">Where the library is.</param>
    /// <returns>False if everything was right already.</returns>
    public bool Write(string place)
    {
        Prepare(place);
        var isChanged = false;
        foreach (var (name, link) in _files)
        {
            var path = Path.Combine(place, name);
            if (File.Exists(path) && File.ReadAllText(path) == link)
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, link);
            isChanged = true;
        }

        // Before the others go, because it says what is what.
        File.WriteAllBytes(Path.Combine(place, Index), JsonSerializer.SerializeToUtf8Bytes(_titles));
        foreach (var path in Directory.EnumerateFiles(place, "*.strm", SearchOption.AllDirectories).ToList())
        {
            var name = Path.GetRelativePath(place, path);
            if (!_files.ContainsKey(name) && !_kept.Contains(name.Split(Path.DirectorySeparatorChar)[0]))
            {
                File.Delete(path);
                isChanged = true;
            }
        }

        foreach (var folder in Directory.EnumerateDirectories(place, "*", SearchOption.AllDirectories).OrderByDescending(folder => folder.Length).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }

        return isChanged;
    }

    private static string FolderOf(TitleName name) =>
        Safe(name.Title) + (name.Year is { } year ? string.Create(CultureInfo.InvariantCulture, $" ({year})") : string.Empty);

    /// <summary>Names come from the provider, so they must not lead anywhere else, and not hold what a disk refuses.</summary>
    private static string Safe(string text)
    {
        var letters = text.Select(letter => char.IsControl(letter) || "<>:\"/\\|?*".Contains(letter, StringComparison.Ordinal) ? ' ' : letter);
        var name = string.Join(' ', string.Concat(letters).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // Jellyfin takes what is in such brackets for an instruction.
        name = name.Replace('[', '(').Replace(']', ')');
        name = (name.Length > 120 ? name[..120] : name).Trim(' ', '.');
        return name.Length == 0 ? "Untitled" : name;
    }
}
