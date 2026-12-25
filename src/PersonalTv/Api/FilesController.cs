using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PersonalTv.Files;
using PersonalTv.Logins;

namespace PersonalTv.Api;

/// <summary>
/// Where the links in the library lead. The server asks itself here, without anybody being signed in, so only the seal
/// in the link lets somebody in.
/// </summary>
/// <param name="logins">The logins.</param>
/// <param name="links">Checks the seal.</param>
/// <param name="relay">Carries the film.</param>
[ApiController]
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("PersonalTv/Files")]
public sealed class FilesController(LoginStore logins, FileLinks links, FileRelay relay) : ControllerBase
{
    /// <summary>Sends a film, an episode or something from the archive.</summary>
    /// <param name="login">The id of the login.</param>
    /// <param name="kind">What it is.</param>
    /// <param name="file">What the provider calls it.</param>
    /// <param name="seal">Shows that the link was made here.</param>
    /// <returns>Ends when all of it was sent.</returns>
    [HttpGet("{login:guid}/{kind}/{**file}")]
    public async Task Get(Guid login, string kind, string file, [FromQuery] string? seal)
    {
        if (!links.IsReal(login, kind, file, seal) || logins.Find(login) is not { } whose)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await relay.Carry(whose, kind, file, HttpContext).ConfigureAwait(false);
    }
}
