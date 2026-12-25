using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using PersonalTv.Xtream;

namespace PersonalTv.Logins;

/// <summary>A login at a television provider, and who may watch with it.</summary>
/// <param name="Id">Never changes, because channels are named after it.</param>
/// <param name="Name">What people see, such as "Mia's TV".</param>
/// <param name="Address">Where the provider is, without anything after the port.</param>
/// <param name="UserName">As the provider gave it.</param>
/// <param name="Password">Never leaves the server, except to the provider.</param>
public sealed record TvLogin(Guid Id, string Name, Uri Address, string UserName, string Password)
{
    /// <summary>Gets the accounts that see these channels. Everyone else does not even see that they exist.</summary>
    public IReadOnlyList<Guid> Viewers { get; init; } = [];

    /// <summary>Gets who entered it for themselves, or null if an administrator did.</summary>
    public Guid? Owner { get; init; }

    /// <summary>Gets how many streams the provider allows at the same time. Zero if it does not say.</summary>
    public int Connections { get; init; }

    /// <summary>Gets which of the provider's channels are shown.</summary>
    public ChannelChoice Choice { get; init; } = new();

    /// <summary>Gets which of the provider's films are shown.</summary>
    public TitleChoice Films { get; init; } = new();

    /// <summary>Gets which of the provider's shows are shown.</summary>
    public TitleChoice Shows { get; init; } = new();

    /// <summary>Gets a value indicating whether programmes that were already on are shown, for channels that keep them.</summary>
    public bool ShowsCatchUp { get; init; }

    /// <summary>The choice for films or for shows.</summary>
    /// <param name="kind">Which of the two.</param>
    /// <returns>The choice.</returns>
    public TitleChoice ChoiceOf(TitleKind kind) => kind == TitleKind.Film ? Films : Shows;

    /// <summary>For logs: says which one it is, and nothing that would let anyone in.</summary>
    /// <returns>The name and the id.</returns>
    public override string ToString() => $"{Name} ({Id:N})";
}

/// <summary>Which channels are shown, and what they are called here.</summary>
public sealed record ChannelChoice
{
    /// <summary>
    /// Gets the chosen groups by the provider's id. A group without channels in the list is shown as a whole, and also
    /// gets the channels that the provider adds later. Begins with none, because many providers have thousands.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<int>> Groups { get; init; } = new Dictionary<string, IReadOnlyList<int>>();

    /// <summary>Gets other names, numbers and pictures, by the provider's id of the channel.</summary>
    public IReadOnlyDictionary<int, ChannelChange> Changes { get; init; } = new Dictionary<int, ChannelChange>();

    /// <summary>Says whether a channel is shown.</summary>
    /// <param name="group">The provider's id of its group.</param>
    /// <param name="stream">The provider's id of the channel.</param>
    /// <returns>True if it is.</returns>
    public bool Shows(string group, int stream) =>
        Groups.TryGetValue(group, out var streams) && (streams.Count == 0 || streams.Contains(stream));
}

/// <summary>Which films or shows are in the library.</summary>
public sealed record TitleChoice
{
    /// <summary>Gets a value indicating whether there is a library at all.</summary>
    public bool IsOn { get; init; }

    /// <summary>
    /// Gets the chosen groups by the provider's id. A group without titles in the list is shown as a whole, and also
    /// gets what the provider adds later. Begins with none, because many providers have tens of thousands.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<int>> Groups { get; init; } = new Dictionary<string, IReadOnlyList<int>>();

    /// <summary>Says whether a film or show is chosen.</summary>
    /// <param name="title">The film or show.</param>
    /// <returns>True if it is.</returns>
    public bool Has(XtreamTitle title)
    {
        ArgumentNullException.ThrowIfNull(title);
        return title.Groups.Any(group => Groups.TryGetValue(group, out var titles) && (titles.Count == 0 || titles.Contains(title.Id)));
    }
}

/// <summary>What is different here from what the provider says. Null leaves it as it is.</summary>
/// <param name="Name">The name.</param>
/// <param name="Number">The number.</param>
/// <param name="Logo">The address of a picture.</param>
public sealed record ChannelChange(string? Name = null, int? Number = null, string? Logo = null)
{
    /// <summary>Gets a value indicating whether it changes nothing.</summary>
    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(Name) && Number is null && string.IsNullOrWhiteSpace(Logo);
}
