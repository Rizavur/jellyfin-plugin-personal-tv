using System;
using System.Collections.Generic;
using PersonalTv.Logins;

namespace PersonalTv.Api;

/// <summary>What somebody is told about a login. There is never a password in it.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name.</param>
/// <param name="CanWatch">Whether the one who asks may watch.</param>
/// <param name="CanEdit">Whether the one who asks may change it.</param>
/// <param name="Owner">Who entered it for themselves.</param>
/// <param name="Connections">How many streams are allowed at the same time. Zero if that is not known.</param>
public sealed record LoginMessage(Guid Id, string Name, bool CanWatch, bool CanEdit, Guid? Owner, int Connections)
{
    /// <summary>Gets where the provider is, for those who may change it.</summary>
    public string? Address { get; init; }

    /// <summary>Gets the user name. Only the one who entered it gets to see it.</summary>
    public string? UserName { get; init; }

    /// <summary>Gets who may watch, for administrators.</summary>
    public IReadOnlyList<Guid>? Viewers { get; init; }

    /// <summary>Gets how many channels are shown. Null if that is not known yet.</summary>
    public int? Channels { get; init; }
}

/// <summary>The logins that somebody has to do with.</summary>
/// <param name="Logins">The logins.</param>
/// <param name="MayAdd">Whether the one who asks may add one.</param>
public sealed record LoginsMessage(IReadOnlyList<LoginMessage> Logins, bool MayAdd);

/// <summary>A login as somebody types it in. What is missing stays as it is.</summary>
public sealed record LoginDraft
{
    /// <summary>Gets the name.</summary>
    public string? Name { get; init; }

    /// <summary>Gets where the provider is.</summary>
    public string? Address { get; init; }

    /// <summary>Gets the user name.</summary>
    public string? UserName { get; init; }

    /// <summary>Gets the password.</summary>
    public string? Password { get; init; }

    /// <summary>Gets who may watch. Only administrators can choose that.</summary>
    public IReadOnlyList<Guid>? Viewers { get; init; }
}

/// <summary>What the provider says about a login right now.</summary>
/// <param name="Connections">How many streams are allowed at the same time.</param>
/// <param name="InUse">How many of them are in use, also outside of this server.</param>
/// <param name="Expires">When it runs out.</param>
/// <param name="IsTrial">Whether it is only for trying.</param>
public sealed record AccountMessage(int Connections, int InUse, DateTimeOffset? Expires, bool IsTrial);

/// <summary>A group of channels to choose from.</summary>
/// <param name="Id">The provider's id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Channels">How many channels are in it.</param>
public sealed record GroupMessage(string Id, string Name, int Channels);

/// <summary>A channel to choose, as the provider calls it.</summary>
/// <param name="Stream">The provider's id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Number">Its number.</param>
/// <param name="Logo">The address of its picture.</param>
/// <param name="HasGuide">Whether it is in the guide.</param>
public sealed record ChannelMessage(int Stream, string Name, int Number, string? Logo, bool HasGuide);

/// <summary>Why something did not work.</summary>
/// <param name="Problem">A word that apps can turn into a sentence.</param>
public sealed record ProblemMessage(string Problem);
