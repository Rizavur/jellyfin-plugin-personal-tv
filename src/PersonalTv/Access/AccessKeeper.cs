using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Events;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PersonalTv.Logins;

namespace PersonalTv.Access;

/// <summary>
/// Keeps every account's list of hidden tags right: when the server starts, when a login changes, and when somebody
/// else changes an account.
/// </summary>
/// <param name="logins">The logins.</param>
/// <param name="users">The accounts.</param>
/// <param name="library">Knows what is still there.</param>
/// <param name="logger">Where to write what happens.</param>
public sealed partial class AccessKeeper(
    LoginStore logins,
    IUserManager users,
    ILibraryManager library,
    ILogger<AccessKeeper> logger) : IHostedService, IDisposable
{
    private readonly SemaphoreSlim _turn = new(1);

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        users.OnUserUpdated += OnUserUpdated;
        if (logins.Gone.Count > 0)
        {
            // Channels, films and programmes of a removed login all carry its tag.
            logins.ForgetGone(logins.Gone.Where(login => library.GetItemList(new InternalItemsQuery
            {
                IncludeInheritedTags = [AccessTags.Of(login)],
                Limit = 1,
            }).Count > 0).ToHashSet());
        }

        await Apply(logins.All, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        users.OnUserUpdated -= OnUserUpdated;
        return Task.CompletedTask;
    }

    /// <summary>Hides from everybody what they may not watch.</summary>
    /// <param name="all">The logins as they are, or as they are about to be.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>A task that ends when every account is right.</returns>
    public async Task Apply(IReadOnlyList<TvLogin> all, CancellationToken cancellation)
    {
        foreach (var account in users.GetUsersIds().ToList())
        {
            await Apply(account, all, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>The same for one account, such as a new one.</summary>
    /// <param name="account">Its id.</param>
    /// <param name="all">The logins.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>A task that ends when the account is right.</returns>
    public async Task Apply(Guid account, IReadOnlyList<TvLogin> all, CancellationToken cancellation)
    {
        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // Asked for in here, so that nothing is written back that has changed meanwhile.
            if (users.GetUserById(account) is not { } user
                || AccessTags.Hidden(account, user.GetPreference(PreferenceKind.BlockedTags), all, logins.Gone) is not { } hidden)
            {
                return;
            }

            user.SetPreference(PreferenceKind.BlockedTags, hidden);
            await users.UpdateUserAsync(user).ConfigureAwait(false);
            LogChanged(user.Username);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _turn.Dispose();

    /// <summary>
    /// A page that was open for longer sends the whole account back as it was, without a login that was added since.
    /// </summary>
    private async void OnUserUpdated(object? sender, GenericEventArgs<User> change)
    {
        try
        {
            await Apply(change.Argument.Id, logins.All, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception problem)
        {
            // Nobody waits for this, so an error would end the server.
            LogFailed(problem);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Set which television logins {User} may use")]
    private partial void LogChanged(string user);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not set who may use which television login")]
    private partial void LogFailed(Exception problem);
}
