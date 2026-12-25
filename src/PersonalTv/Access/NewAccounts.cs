using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Events;
using PersonalTv.Logins;

namespace PersonalTv.Access;

/// <summary>Somebody new sees nobody's television, until they are allowed to.</summary>
/// <param name="keeper">Hides it.</param>
/// <param name="logins">The logins.</param>
public sealed class NewAccounts(AccessKeeper keeper, LoginStore logins) : IEventConsumer<UserCreatedEventArgs>
{
    /// <inheritdoc />
    public Task OnEvent(UserCreatedEventArgs eventArgs) =>
        keeper.Apply(eventArgs.Argument.Id, logins.All, CancellationToken.None);
}
