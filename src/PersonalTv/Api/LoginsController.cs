using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PersonalTv.Library;
using PersonalTv.Logins;
using PersonalTv.Tuner;
using PersonalTv.Xtream;

namespace PersonalTv.Api;

/// <summary>What apps talk to.</summary>
/// <param name="logins">The logins.</param>
/// <param name="keeper">Changes them.</param>
/// <param name="channels">Their channels.</param>
/// <param name="titles">Their films and shows.</param>
/// <param name="client">Asks the provider.</param>
/// <param name="users">The accounts.</param>
/// <param name="plugins">Finds the settings of this plugin.</param>
[ApiController]
[Authorize]
[Route("PersonalTv")]
[Produces(MediaTypeNames.Application.Json)]
public sealed class LoginsController(
    LoginStore logins,
    LoginKeeper keeper,
    ChannelStore channels,
    TitleStore titles,
    XtreamClient client,
    IUserManager users,
    IPluginManager plugins) : ControllerBase
{
    /// <summary>More than anyone needs, and few enough that nobody can fill the server with them.</summary>
    private const int MostOwnLogins = 3;

    /// <summary>All logins that somebody has to do with. Administrators see that the others exist.</summary>
    /// <returns>The logins.</returns>
    [HttpGet("Logins")]
    public ActionResult<LoginsMessage> GetLogins()
    {
        var me = Me();
        var mine = logins.All.Where(login => me.IsAdministrator || login.Owner == me.Id || login.Viewers.Contains(me.Id));
        return Ok(new LoginsMessage([.. mine.Select(login => Message(login, me))], me.IsAdministrator || MayAdd(me)));
    }

    /// <summary>Adds a login. Without administrator rights, it is for oneself.</summary>
    /// <param name="draft">The login.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The login as it is now.</returns>
    [HttpPost("Logins")]
    public async Task<ActionResult<LoginMessage>> AddLogin([FromBody] LoginDraft draft, CancellationToken cancellation)
    {
        var me = Me();
        if (!me.IsAdministrator && !MayAdd(me))
        {
            return Forbid();
        }

        if (XtreamClient.ReadAddress(draft.Address) is not { } address)
        {
            return Refused("InvalidAddress");
        }

        if (string.IsNullOrWhiteSpace(draft.UserName) || string.IsNullOrWhiteSpace(draft.Password))
        {
            return Refused("MissingLogin");
        }

        var login = new TvLogin(Guid.NewGuid(), Name(draft.Name) ?? address.Host, address, draft.UserName.Trim(), draft.Password.Trim())
        {
            Owner = me.IsAdministrator ? null : me.Id,
            Viewers = me.IsAdministrator ? Known(draft.Viewers ?? [me.Id]) : [me.Id],
        };
        return await Save(login, me, cancellation).ConfigureAwait(false);
    }

    /// <summary>Changes a login.</summary>
    /// <param name="id">Its id.</param>
    /// <param name="draft">What is different.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The login as it is now.</returns>
    [HttpPut("Logins/{id:guid}")]
    public async Task<ActionResult<LoginMessage>> ChangeLogin(Guid id, [FromBody] LoginDraft draft, CancellationToken cancellation)
    {
        var me = Me();
        if (Editable(id, me) is not { } login)
        {
            return NotFound();
        }

        var address = draft.Address is null ? login.Address : XtreamClient.ReadAddress(draft.Address);
        if (address is null)
        {
            return Refused("InvalidAddress");
        }

        // Otherwise somebody could send the password that is kept here to a server of their own.
        if (address != login.Address && string.IsNullOrWhiteSpace(draft.Password))
        {
            return Refused("MissingLogin");
        }

        return await Save(
            login with
            {
                Name = Name(draft.Name) ?? login.Name,
                Address = address,
                UserName = string.IsNullOrWhiteSpace(draft.UserName) ? login.UserName : draft.UserName.Trim(),
                Password = string.IsNullOrWhiteSpace(draft.Password) ? login.Password : draft.Password.Trim(),
                Viewers = me.IsAdministrator ? Known(draft.Viewers ?? login.Viewers) : login.Viewers,
            },
            me,
            cancellation).ConfigureAwait(false);
    }

    /// <summary>Removes a login with its channels.</summary>
    /// <param name="id">Its id.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>Nothing.</returns>
    [HttpDelete("Logins/{id:guid}")]
    public async Task<ActionResult> RemoveLogin(Guid id, CancellationToken cancellation) =>
        Editable(id, Me()) is not null && await keeper.Remove(id, cancellation).ConfigureAwait(false) ? NoContent() : NotFound();

    /// <summary>Asks the provider how a login does.</summary>
    /// <param name="id">Its id.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>What the provider says.</returns>
    [HttpGet("Logins/{id:guid}/Account")]
    public async Task<ActionResult<AccountMessage>> GetAccount(Guid id, CancellationToken cancellation) =>
        await With(id, async login =>
        {
            var account = await client.GetAccount(login, cancellation).ConfigureAwait(false);
            return new AccountMessage(account.Connections, account.InUse, account.Expires, account.IsTrial);
        }).ConfigureAwait(false);

    /// <summary>The groups to choose from.</summary>
    /// <param name="id">The id of the login.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All groups with channels in them.</returns>
    [HttpGet("Logins/{id:guid}/Groups")]
    public async Task<ActionResult<IReadOnlyList<GroupMessage>>> GetGroups(Guid id, CancellationToken cancellation) =>
        await With<IReadOnlyList<GroupMessage>>(id, async login =>
        {
            var list = await channels.Everything(login, mayBeOld: true, cancellation).ConfigureAwait(false);
            var counts = list.Channels.CountBy(channel => channel.Group).ToDictionary();
            return [.. from provided in list.Groups
                       let count = counts.GetValueOrDefault(provided.Id)
                       where count > 0
                       select new GroupMessage(provided.Id, provided.Name, count)];
        }).ConfigureAwait(false);

    /// <summary>The channels of a group to choose from.</summary>
    /// <param name="id">The id of the login.</param>
    /// <param name="group">The provider's id of the group, which can hold any character.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All of its channels.</returns>
    [HttpGet("Logins/{id:guid}/Groups/Channels")]
    public async Task<ActionResult<IReadOnlyList<ChannelMessage>>> GetChannels(
        Guid id,
        [FromQuery] string group,
        CancellationToken cancellation) =>
        await With<IReadOnlyList<ChannelMessage>>(id, async login =>
        {
            var list = await channels.Everything(login, mayBeOld: true, cancellation).ConfigureAwait(false);
            return [.. list.Channels.Where(channel => channel.Group == group).Select(Message)];
        }).ConfigureAwait(false);

    /// <summary>The channels that are chosen, as the provider calls them.</summary>
    /// <param name="id">The id of the login.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The channels.</returns>
    [HttpGet("Logins/{id:guid}/Channels")]
    public async Task<ActionResult<IReadOnlyList<ChannelMessage>>> GetChosen(Guid id, CancellationToken cancellation) =>
        await With<IReadOnlyList<ChannelMessage>>(id, async login =>
        {
            var list = await channels.Everything(login, mayBeOld: true, cancellation).ConfigureAwait(false);
            return [.. list.Channels.Where(channel => login.Choice.Shows(channel.Group, channel.Stream)).Select(Message)];
        }).ConfigureAwait(false);

    /// <summary>The groups of films or shows to choose from.</summary>
    /// <param name="id">The id of the login.</param>
    /// <param name="kind">"Film" or "Show".</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All groups with something in them.</returns>
    [HttpGet("Logins/{id:guid}/Titles/{kind}/Groups")]
    public async Task<ActionResult<IReadOnlyList<TitleGroupMessage>>> GetTitleGroups(Guid id, TitleKind kind, CancellationToken cancellation) =>
        await With<IReadOnlyList<TitleGroupMessage>>(id, async login =>
        {
            var list = await titles.Everything(login, kind, mayBeOld: true, cancellation).ConfigureAwait(false);
            var counts = list.Titles.SelectMany(title => title.Groups).CountBy(group => group).ToDictionary();
            return [.. from provided in list.Groups
                       let count = counts.GetValueOrDefault(provided.Id)
                       where count > 0
                       select new TitleGroupMessage(provided.Id, provided.Name, count)];
        }).ConfigureAwait(false);

    /// <summary>The films or shows of a group to choose from.</summary>
    /// <param name="id">The id of the login.</param>
    /// <param name="kind">"Film" or "Show".</param>
    /// <param name="group">The provider's id of the group, which can hold any character.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>All of them.</returns>
    [HttpGet("Logins/{id:guid}/Titles/{kind}")]
    public async Task<ActionResult<IReadOnlyList<TitleMessage>>> GetTitles(
        Guid id,
        TitleKind kind,
        [FromQuery] string group,
        CancellationToken cancellation) =>
        await With<IReadOnlyList<TitleMessage>>(id, async login =>
        {
            var list = await titles.Everything(login, kind, mayBeOld: true, cancellation).ConfigureAwait(false);
            return [.. list.Titles.Where(title => title.Groups.Contains(group))
                .Select(title => new TitleMessage(title.Id, title.Name, title.Year, title.Picture))];
        }).ConfigureAwait(false);

    /// <summary>What is shown.</summary>
    /// <param name="id">The id of the login.</param>
    /// <returns>The choice.</returns>
    [HttpGet("Logins/{id:guid}/Choice")]
    public ActionResult<ChoiceMessage> GetChoice(Guid id) => Editable(id, Me()) is { } login
        ? Ok(new ChoiceMessage
        {
            Groups = login.Choice.Groups,
            Changes = login.Choice.Changes,
            Films = login.Films,
            Shows = login.Shows,
            CatchUp = login.ShowsCatchUp,
        })
        : NotFound();

    /// <summary>
    /// Chooses what is shown. The guide and the libraries are updated afterwards, which can take minutes.
    /// </summary>
    /// <param name="id">The id of the login.</param>
    /// <param name="choice">The choice.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>The login as it is now.</returns>
    [HttpPut("Logins/{id:guid}/Choice")]
    public async Task<ActionResult<LoginMessage>> SetChoice(Guid id, [FromBody] ChoiceMessage choice, CancellationToken cancellation)
    {
        var me = Me();
        var changes = choice.Changes.Where(change => !change.Value.IsEmpty).ToDictionary();
        if (Editable(id, me) is not { } login)
        {
            return NotFound();
        }

        // Only what is different becomes something new, because that is what is read again.
        var next = login with { ShowsCatchUp = choice.CatchUp ?? login.ShowsCatchUp };
        next = IsSame(login.Choice.Groups, choice.Groups) && login.Choice.Changes.Count == changes.Count && !login.Choice.Changes.Except(changes).Any()
            ? next : next with { Choice = new ChannelChoice { Groups = choice.Groups, Changes = changes } };
        next = choice.Films is not { } films || (films.IsOn == login.Films.IsOn && IsSame(login.Films.Groups, films.Groups))
            ? next : next with { Films = films };
        next = choice.Shows is not { } shows || (shows.IsOn == login.Shows.IsOn && IsSame(login.Shows.Groups, shows.Groups))
            ? next : next with { Shows = shows };
        return await Save(next, me, cancellation).ConfigureAwait(false);
    }

    private static bool IsSame(IReadOnlyDictionary<string, IReadOnlyList<int>> one, IReadOnlyDictionary<string, IReadOnlyList<int>> other) =>
        one.Count == other.Count && one.All(group => other.TryGetValue(group.Key, out var entries) && group.Value.ToHashSet().SetEquals(entries));

    private static string? Name(string? text)
    {
        text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text[..Math.Min(text.Length, 60)];
    }

    private static ChannelMessage Message(XtreamChannel channel) =>
        new(channel.Stream, channel.Name, channel.Number, channel.Logo, channel.GuideId is not null, channel.ArchiveDays);

    private Person Me()
    {
        // Jellyfin's own names for these, which are not in the parts that plugins can use.
        var id = Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var known) ? known : Guid.Empty;
        return new Person(id, User.IsInRole("Administrator"));
    }

    /// <summary>A login that somebody may change. One that they may not is one that they do not hear about.</summary>
    private TvLogin? Editable(Guid id, Person me) =>
        logins.Find(id) is { } login && (me.IsAdministrator || login.Owner == me.Id) ? login : null;

    private bool MayAdd(Person me) =>
        plugins.GetPlugin(Plugin.Key)?.Instance is Plugin { Configuration.AllowsOwnLogins: true }
        && users.GetUserById(me.Id)?.HasPermission(PermissionKind.EnableLiveTvAccess) == true
        && logins.All.Count(login => login.Owner == me.Id) < MostOwnLogins;

    /// <summary>Leaves out accounts that are gone, and keys, which are nobody.</summary>
    private IReadOnlyList<Guid> Known(IReadOnlyList<Guid> viewers) => [.. users.GetUsersIds().Intersect(viewers)];

    private LoginMessage Message(TvLogin login, Person me)
    {
        var canEdit = me.IsAdministrator || login.Owner == me.Id;
        return new LoginMessage(login.Id, login.Name, login.Viewers.Contains(me.Id), canEdit, login.Owner, login.Connections)
        {
            Address = canEdit ? login.Address.GetLeftPart(UriPartial.Authority) : null,
            UserName = canEdit && (login.Owner ?? me.Id) == me.Id ? login.UserName : null,
            Viewers = me.IsAdministrator ? login.Viewers : null,
            Channels = channels.Count(login),
        };
    }

    private async Task<ActionResult<LoginMessage>> Save(TvLogin login, Person me, CancellationToken cancellation)
    {
        try
        {
            return Ok(Message(await keeper.Save(login, cancellation).ConfigureAwait(false), me));
        }
        catch (XtreamException problem)
        {
            return Refused(problem.Problem.ToString());
        }
    }

    private async Task<ActionResult<T>> With<T>(Guid id, Func<TvLogin, Task<T>> answer)
    {
        if (Editable(id, Me()) is not { } login)
        {
            return NotFound();
        }

        try
        {
            return Ok(await answer(login).ConfigureAwait(false));
        }
        catch (XtreamException problem)
        {
            return Refused(problem.Problem.ToString());
        }
    }

    private ObjectResult Refused(string problem) => StatusCode(StatusCodes.Status422UnprocessableEntity, new ProblemMessage(problem));

    private sealed record Person(Guid Id, bool IsAdministrator);
}
