using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace PersonalTv.Tests;

/// <summary>
/// Stands in for one of Jellyfin's large interfaces. A test says what the few calls it needs do, and any other call is
/// an error.
/// </summary>
[SuppressMessage("Performance", "CA1852", Justification = "DispatchProxy makes a type of its own out of it")]
internal class Pretend<T> : DispatchProxy
    where T : class
{
    private readonly Dictionary<string, Func<object?[], object?>> _answers = [];
    private readonly Dictionary<string, Delegate?> _listeners = [];

    public static (T It, Pretend<T> Settings) New()
    {
        var it = Create<T, Pretend<T>>();
        return (it, (Pretend<T>)(object)it);
    }

    public Pretend<T> On(string method, Func<object?[], object?> answer)
    {
        _answers[method] = answer;
        return this;
    }

    /// <summary>Lets something happen that others listen to.</summary>
    public void Raise(string what, object change) => _listeners.GetValueOrDefault(what)?.DynamicInvoke(null, change);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;
        if (name.StartsWith("add_", StringComparison.Ordinal))
        {
            _listeners[name[4..]] = Delegate.Combine(_listeners.GetValueOrDefault(name[4..]), (Delegate)args![0]!);
            return null;
        }

        if (name.StartsWith("remove_", StringComparison.Ordinal))
        {
            _listeners[name[7..]] = Delegate.Remove(_listeners.GetValueOrDefault(name[7..]), (Delegate)args![0]!);
            return null;
        }

        return _answers.TryGetValue(name, out var answer)
            ? answer(args ?? [])
            : throw new InvalidOperationException($"Nobody said what {typeof(T).Name}.{name} does");
    }
}
