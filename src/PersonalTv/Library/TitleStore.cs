using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PersonalTv.Logins;
using PersonalTv.Xtream;

namespace PersonalTv.Library;

/// <summary>A provider's films or shows, whether they are chosen or not.</summary>
/// <param name="Groups">The groups.</param>
/// <param name="Titles">The films or shows.</param>
public sealed record TitleList(IReadOnlyList<XtreamGroup> Groups, IReadOnlyList<XtreamTitle> Titles);

/// <summary>
/// The films and shows of each login. Remembers the last good answer, also on the disk: a provider that does not answer
/// for an hour must not empty anybody's library.
/// </summary>
/// <param name="client">Asks the provider.</param>
/// <param name="folder">Where the answers are kept. They hold no passwords.</param>
/// <param name="clock">Says how old they are.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class TitleStore(XtreamClient client, string folder, TimeProvider clock, ILogger<TitleStore> logger) : IDisposable
{
    /// <summary>How long episodes are believed if the provider does not say when a show has changed.</summary>
    private static readonly TimeSpan _short = TimeSpan.FromDays(2);

    /// <summary>And if it does, because not all of them keep to it.</summary>
    private static readonly TimeSpan _long = TimeSpan.FromDays(30);

    private readonly ConcurrentDictionary<(Guid, TitleKind), TitleList> _lists = new();
    private readonly SemaphoreSlim _turn = new(1);

    private sealed record Known(long? Changed, DateTimeOffset Asked, IReadOnlyList<XtreamEpisode> Episodes);

    /// <summary>Gets everything a provider has of one kind.</summary>
    /// <param name="login">The login.</param>
    /// <param name="kind">Films or shows.</param>
    /// <param name="mayBeOld">False asks the provider, and takes the last list only if it does not answer.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The list.</returns>
    public async Task<TitleList> Everything(TvLogin login, TitleKind kind, bool mayBeOld, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        if (mayBeOld && _lists.TryGetValue((login.Id, kind), out var known))
        {
            return known;
        }

        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(FolderOf(login.Id), kind + ".json");
            var last = _lists.GetValueOrDefault((login.Id, kind)) ?? Read<TitleList>(path);
            if (mayBeOld && last is not null)
            {
                return _lists[(login.Id, kind)] = last;
            }

            try
            {
                var list = new TitleList(
                    await client.GetGroups(login, kind, cancellation).ConfigureAwait(false),
                    await client.GetTitles(login, kind, cancellation).ConfigureAwait(false));
                if (list.Titles.Count == 0 && last is { Titles.Count: > 0 })
                {
                    // An empty list with a friendly face is how many of them say that something is wrong.
                    LogKept(login, kind, XtreamProblem.NoAnswer);
                    return _lists[(login.Id, kind)] = last;
                }

                Write(path, list);
                return _lists[(login.Id, kind)] = list;
            }
            catch (XtreamException problem) when (last is not null)
            {
                LogKept(login, kind, problem.Problem);
                return _lists[(login.Id, kind)] = last;
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Gets the episodes of a show. Asks the provider only if there can be new ones.</summary>
    /// <param name="login">The login.</param>
    /// <param name="show">The show.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The episodes, or null if nobody knows them.</returns>
    public async Task<IReadOnlyList<XtreamEpisode>?> Episodes(TvLogin login, XtreamTitle show, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(show);
        var path = Path.Combine(FolderOf(login.Id), "episodes", show.Id.ToString(CultureInfo.InvariantCulture) + ".json");
        var last = Read<Known>(path);
        var now = clock.GetUtcNow();
        if (last is not null && last.Changed == show.Changed && now - last.Asked < (show.Changed is null ? _short : _long))
        {
            return last.Episodes;
        }

        try
        {
            var episodes = await client.GetEpisodes(login, show.Id, cancellation).ConfigureAwait(false);
            if (episodes.Count == 0 && last is { Episodes.Count: > 0 })
            {
                return last.Episodes;
            }

            Write(path, new Known(show.Changed, now, episodes));
            return episodes;
        }
        catch (XtreamException problem)
        {
            LogNoEpisodes(login, show.Id, problem.Problem);
            return last?.Episodes;
        }
    }

    /// <summary>Forgets a login that was removed, or now leads to another provider.</summary>
    /// <param name="login">Its id.</param>
    public void Forget(Guid login)
    {
        foreach (var kind in Enum.GetValues<TitleKind>())
        {
            _lists.TryRemove((login, kind), out _);
        }

        if (Directory.Exists(FolderOf(login)))
        {
            Directory.Delete(FolderOf(login), recursive: true);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _turn.Dispose();

    private static T? Read<T>(string path)
        where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) : null;
        }
        catch (Exception problem) when (problem is IOException or JsonException)
        {
            // Only a memory of what the provider said. It will say it again.
            return null;
        }
    }

    private string FolderOf(Guid login) => Path.Combine(folder, login.ToString("N", CultureInfo.InvariantCulture));

    private void Write<T>(string path, T answer)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(answer));
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            LogNotWritten(problem);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: no new list ({Kind}, {Problem}), so the last one stays")]
    private partial void LogKept(TvLogin login, TitleKind kind, XtreamProblem problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: the episodes of show {Show} are not known ({Problem})")]
    private partial void LogNoEpisodes(TvLogin login, int show, XtreamProblem problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "What the provider said could not be kept on the disk")]
    private partial void LogNotWritten(Exception problem);
}
