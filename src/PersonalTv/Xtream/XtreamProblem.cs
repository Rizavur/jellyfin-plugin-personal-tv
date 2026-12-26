using System;

namespace PersonalTv.Xtream;

/// <summary>Why a provider could not be used.</summary>
public enum XtreamProblem
{
    /// <summary>Nothing answers at the address.</summary>
    NoAnswer,

    /// <summary>Something answers, but it is not such a provider.</summary>
    NotAProvider,

    /// <summary>The user name or password is wrong.</summary>
    WrongLogin,

    /// <summary>The login ran out, or was blocked.</summary>
    Expired,

    /// <summary>The address leads into the home network, which only an administrator may choose.</summary>
    NotAllowed,
}

/// <summary>A provider could not be used. Never says the address, because that can hold the password.</summary>
/// <param name="problem">Why.</param>
/// <param name="inner">What went wrong underneath.</param>
public sealed class XtreamException(XtreamProblem problem, Exception? inner = null)
    : Exception($"The television provider could not be used: {problem}", inner)
{
    /// <summary>Gets why.</summary>
    public XtreamProblem Problem { get; } = problem;

    /// <summary>Gets the number that the provider answered with, if it did.</summary>
    public int? Status { get; init; }
}
