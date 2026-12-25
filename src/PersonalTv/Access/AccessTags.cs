using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PersonalTv.Logins;

namespace PersonalTv.Access;

/// <summary>
/// Decides who sees which channels, with something Jellyfin has already: each account has a list of tags that it must
/// not see, and every app and every page of the server keeps to it.
/// </summary>
/// <remarks>
/// Each login has a tag. Its channels and programmes carry it, and everyone who may not watch gets it on their list.
/// </remarks>
public static class AccessTags
{
    /// <summary>What each of these tags begins with. Apps can leave them out where they show tags.</summary>
    public const string Prefix = "personal-tv-";

    /// <summary>The tag of a login.</summary>
    /// <param name="login">The id of the login.</param>
    /// <returns>The tag.</returns>
    public static string Of(Guid login) => Prefix + login.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Works out which tags an account must not see.</summary>
    /// <param name="account">The account.</param>
    /// <param name="hidden">What its list has now. Everything that is not about television stays.</param>
    /// <param name="logins">All logins.</param>
    /// <param name="gone">Removed logins whose channels may still be there. Nobody sees those.</param>
    /// <returns>The new list, or null if the present one is right.</returns>
    public static string[]? Hidden(Guid account, IReadOnlyCollection<string> hidden, IEnumerable<TvLogin> logins, IEnumerable<Guid> gone)
    {
        ArgumentNullException.ThrowIfNull(hidden);
        ArgumentNullException.ThrowIfNull(logins);
        var isOurs = hidden.ToLookup(tag => tag.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase));
        var wanted = logins.Where(login => !login.Viewers.Contains(account)).Select(login => login.Id).Concat(gone).Select(Of).ToList();
        return isOurs[true].Order(StringComparer.Ordinal).SequenceEqual(wanted.Order(StringComparer.Ordinal), StringComparer.Ordinal)
            ? null
            : [.. isOurs[false], .. wanted];
    }
}
