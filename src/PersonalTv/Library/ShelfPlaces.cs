using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PersonalTv.Xtream;

namespace PersonalTv.Library;

/// <summary>Where the small files are that stand for films and episodes. Each login has a folder for either.</summary>
/// <param name="folder">Holds nothing else.</param>
public sealed class ShelfPlaces(string folder)
{
    /// <summary>The folder of a login for films or for shows.</summary>
    /// <param name="login">The id of the login.</param>
    /// <param name="kind">Which of the two.</param>
    /// <returns>The folder, whether it is there or not.</returns>
    public string Of(Guid login, TitleKind kind) => Path.Combine(folder, login.ToString("N"), NameOf(kind));

    /// <summary>All folders that are there.</summary>
    /// <returns>Whose they are.</returns>
    public IReadOnlyList<(Guid Login, TitleKind Kind)> All() => !Directory.Exists(folder)
        ? []
        : [.. from place in Directory.EnumerateDirectories(folder)
              from kind in Enum.GetValues<TitleKind>()
              where Guid.TryParseExact(Path.GetFileName(place), "N", out _) && Directory.Exists(Path.Combine(place, NameOf(kind)))
              select (Guid.ParseExact(Path.GetFileName(place), "N"), kind)];

    /// <summary>The opposite of <see cref="Of"/>.</summary>
    /// <param name="path">A file or folder.</param>
    /// <returns>Whose it is and the first folder in there, or null if it is somewhere else.</returns>
    internal (Guid Login, TitleKind Kind, string Name)? Meaning(string? path)
    {
        if (path is null || !path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || path[(folder.Length + 1)..].Split(Path.DirectorySeparatorChar) is not [var whose, var what, var name, ..]
            || !Guid.TryParseExact(whose, "N", out var login))
        {
            return null;
        }

        return Enum.GetValues<TitleKind>().Where(kind => NameOf(kind) == what).Select(kind => ((Guid, TitleKind, string)?)(login, kind, name)).FirstOrDefault();
    }

    /// <summary>Removes a folder with everything in it.</summary>
    /// <param name="login">The id of the login.</param>
    /// <param name="kind">Which of the two.</param>
    internal void Remove(Guid login, TitleKind kind)
    {
        Directory.Delete(Of(login, kind), recursive: true);
        var whole = Path.GetDirectoryName(Of(login, kind))!;
        if (!Directory.EnumerateFileSystemEntries(whole).Any())
        {
            Directory.Delete(whole);
        }
    }

    private static string NameOf(TitleKind kind) => kind == TitleKind.Film ? "films" : "shows";
}
