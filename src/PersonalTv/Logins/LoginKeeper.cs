using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using PersonalTv.Access;
using PersonalTv.Guide;
using PersonalTv.Library;
using PersonalTv.Tuner;
using PersonalTv.Xtream;

namespace PersonalTv.Logins;

/// <summary>Changes logins, with everything that has to follow.</summary>
/// <param name="logins">Keeps them.</param>
/// <param name="access">Hides them from everyone else.</param>
/// <param name="client">Asks the provider.</param>
/// <param name="channels">Their channels.</param>
/// <param name="guides">Their guides.</param>
/// <param name="titles">Their films and shows.</param>
/// <param name="shelves">Their libraries.</param>
/// <param name="settings">Tells Jellyfin.</param>
public sealed class LoginKeeper(
    LoginStore logins,
    AccessKeeper access,
    XtreamClient client,
    ChannelStore channels,
    GuideStore guides,
    TitleStore titles,
    ShelfKeeper shelves,
    TunerSettings settings) : IHostedService, IDisposable
{
    private readonly SemaphoreSlim _turn = new(1);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        settings.Match(logins.All);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Adds a login or changes one, if the provider accepts it.</summary>
    /// <param name="login">The login as it should be.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The login as it is now, with what the provider said.</returns>
    public async Task<TvLogin> Save(TvLogin login, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        var last = logins.Find(login.Id);
        var isSameWay = last is not null
            && (last.Address, last.UserName, last.Password) == (login.Address, login.UserName, login.Password);
        if (!isSameWay)
        {
            var account = await client.GetAccount(login, cancellation).ConfigureAwait(false);
            login = login with { Connections = account.Connections };
        }

        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // Hidden first and there afterwards. The other way round, everyone would see it for a moment.
            var next = logins.Find(login.Id) is null
                ? [.. logins.All, login]
                : logins.All.Select(other => other.Id == login.Id ? login : other);
            await access.Apply([.. next], CancellationToken.None).ConfigureAwait(false);
            logins.Save(login);
            if (!isSameWay)
            {
                channels.Forget(login.Id);
                guides.Forget(login.Id);
                titles.Forget(login.Id);
            }
            else
            {
                guides.TryAgain(login.Id);
            }

            settings.Match(logins.All);
        }
        finally
        {
            _turn.Release();
        }

        // Who may watch and what it is called does not need a new guide, but what is shown does.
        if (!isSameWay || !ReferenceEquals(last!.Choice, login.Choice))
        {
            settings.UpdateGuide();
        }

        if (!isSameWay || !ReferenceEquals(last!.Films, login.Films) || !ReferenceEquals(last.Shows, login.Shows)
            || !last.Viewers.SequenceEqual(login.Viewers))
        {
            shelves.UpdateSoon();
        }

        if ((last?.ShowsCatchUp ?? false) != login.ShowsCatchUp || (login.ShowsCatchUp && !ReferenceEquals(last!.Choice, login.Choice)))
        {
            settings.UpdateCatchUp();
        }

        return login;
    }

    /// <summary>Removes a login with its channels.</summary>
    /// <param name="id">Its id.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>False if there was none.</returns>
    public async Task<bool> Remove(Guid id, CancellationToken cancellation)
    {
        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!logins.Remove(id))
            {
                return false;
            }

            channels.Forget(id);
            guides.Forget(id);
            titles.Forget(id);
            await access.Apply(logins.All, CancellationToken.None).ConfigureAwait(false);
            settings.Match(logins.All);
        }
        finally
        {
            _turn.Release();
        }

        // Jellyfin removes everything with these. Until then, it is hidden from everybody.
        settings.UpdateGuide();
        settings.UpdateCatchUp();
        shelves.UpdateSoon();
        return true;
    }

    /// <inheritdoc />
    public void Dispose() => _turn.Dispose();
}
