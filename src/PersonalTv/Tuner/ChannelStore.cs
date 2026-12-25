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

namespace PersonalTv.Tuner;

/// <summary>A provider's groups and channels, whether they are chosen or not.</summary>
/// <param name="Groups">The groups.</param>
/// <param name="Channels">The channels.</param>
public sealed record ProviderList(IReadOnlyList<XtreamGroup> Groups, IReadOnlyList<XtreamChannel> Channels);

/// <summary>The chosen channels of a login, with the names and numbers they have here.</summary>
public sealed class ShownChannels
{
    private readonly TvLogin _login;
    private readonly ProviderList _list;
    private readonly Dictionary<int, XtreamChannel> _byStream = [];

    /// <summary>Initializes a new instance of the <see cref="ShownChannels"/> class.</summary>
    /// <param name="login">The login with the choice.</param>
    /// <param name="list">Everything the provider has.</param>
    public ShownChannels(TvLogin login, ProviderList list)
    {
        ArgumentNullException.ThrowIfNull(login);
        ArgumentNullException.ThrowIfNull(list);
        _login = login;
        _list = list;
        foreach (var channel in list.Channels.Where(channel => login.Choice.Shows(channel.Group, channel.Stream)))
        {
            // Some providers list a channel in two groups.
            _byStream.TryAdd(channel.Stream, Changed(channel, login.Choice.Changes.GetValueOrDefault(channel.Stream)));
        }

        All = [.. _byStream.Values];
    }

    /// <summary>Gets all of them, in the provider's order.</summary>
    public IReadOnlyList<XtreamChannel> All { get; }

    /// <summary>Finds one of them.</summary>
    /// <param name="stream">The provider's id.</param>
    /// <returns>The channel, or null if it is not shown.</returns>
    public XtreamChannel? Find(int stream) => _byStream.GetValueOrDefault(stream);

    /// <summary>Whether this is still right.</summary>
    internal bool IsFrom(TvLogin login, ProviderList list) => ReferenceEquals(_login, login) && ReferenceEquals(_list, list);

    private static XtreamChannel Changed(XtreamChannel channel, ChannelChange? change) => change is null
        ? channel
        : channel with
        {
            Name = string.IsNullOrWhiteSpace(change.Name) ? channel.Name : change.Name.Trim(),
            Number = change.Number ?? channel.Number,
            Logo = string.IsNullOrWhiteSpace(change.Logo) ? channel.Logo : change.Logo.Trim(),
        };
}

/// <summary>
/// The channels of each login. Remembers the last good list, also on the disk: a provider that does not answer for an
/// hour must not make Jellyfin throw all its channels away, together with everybody's favourites.
/// </summary>
/// <param name="client">Asks the provider.</param>
/// <param name="folder">Where the lists are kept. They hold no passwords.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class ChannelStore(XtreamClient client, string folder, ILogger<ChannelStore> logger) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, ProviderList> _lists = new();
    private readonly ConcurrentDictionary<Guid, ShownChannels> _shown = new();
    private readonly SemaphoreSlim _turn = new(1);

    /// <summary>Gets everything a provider has.</summary>
    /// <param name="login">The login.</param>
    /// <param name="mayBeOld">False asks the provider, and takes the last list only if it does not answer.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The list.</returns>
    public async Task<ProviderList> Everything(TvLogin login, bool mayBeOld, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        if (mayBeOld && _lists.TryGetValue(login.Id, out var known))
        {
            return known;
        }

        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var last = _lists.GetValueOrDefault(login.Id) ?? Read(login.Id);
            if (mayBeOld && last is not null)
            {
                return _lists[login.Id] = last;
            }

            try
            {
                var list = new ProviderList(
                    await client.GetGroups(login, cancellation).ConfigureAwait(false),
                    await client.GetChannels(login, null, cancellation).ConfigureAwait(false));
                if (list.Channels.Count == 0 && last is { Channels.Count: > 0 })
                {
                    // An empty list with a friendly face is how many of them say that something is wrong.
                    LogKept(login, XtreamProblem.NoAnswer);
                    return _lists[login.Id] = last;
                }

                Write(login.Id, list);
                return _lists[login.Id] = list;
            }
            catch (XtreamException problem) when (last is not null)
            {
                LogKept(login, problem.Problem);
                return _lists[login.Id] = last;
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Gets the channels that are shown.</summary>
    /// <param name="login">The login.</param>
    /// <param name="mayBeOld">See <see cref="Everything"/>.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The chosen channels, with the names and numbers they have here.</returns>
    public async Task<ShownChannels> Shown(TvLogin login, bool mayBeOld, CancellationToken cancellation)
    {
        var list = await Everything(login, mayBeOld, cancellation).ConfigureAwait(false);
        // Jellyfin asks once for every channel, so this is worked out only when something changed.
        return _shown.AddOrUpdate(
            login.Id,
            _ => new ShownChannels(login, list),
            (_, last) => last.IsFrom(login, list) ? last : new ShownChannels(login, list));
    }

    /// <summary>How many channels of a login are shown.</summary>
    /// <param name="login">The login.</param>
    /// <returns>The number, or null if nobody asked for them yet.</returns>
    public int? Count(TvLogin login)
    {
        ArgumentNullException.ThrowIfNull(login);
        return _lists.TryGetValue(login.Id, out var list) ? new ShownChannels(login, list).All.Count : null;
    }

    /// <summary>Forgets a login that was removed, or now leads to another provider.</summary>
    /// <param name="login">Its id.</param>
    public void Forget(Guid login)
    {
        _lists.TryRemove(login, out _);
        _shown.TryRemove(login, out _);
        // Complains if the folder is not there, but not if the file is not.
        if (File.Exists(FileOf(login)))
        {
            File.Delete(FileOf(login));
        }
    }

    /// <inheritdoc />
    public void Dispose() => _turn.Dispose();

    private string FileOf(Guid login) => Path.Combine(folder, login.ToString("N", CultureInfo.InvariantCulture) + ".json");

    private ProviderList? Read(Guid login)
    {
        try
        {
            return File.Exists(FileOf(login)) ? JsonSerializer.Deserialize<ProviderList>(File.ReadAllBytes(FileOf(login))) : null;
        }
        catch (Exception problem) when (problem is IOException or JsonException)
        {
            // Only a memory of what the provider said. It will say it again.
            return null;
        }
    }

    private void Write(Guid login, ProviderList list)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(FileOf(login), JsonSerializer.SerializeToUtf8Bytes(list));
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            LogNotWritten(problem);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Login}: no new list of channels ({Problem}), so the last one stays")]
    private partial void LogKept(TvLogin login, XtreamProblem problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The list of channels could not be kept on the disk")]
    private partial void LogNotWritten(Exception problem);
}
