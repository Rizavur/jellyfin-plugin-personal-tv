using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using PersonalTv.Logins;

namespace PersonalTv.Files;

/// <summary>
/// Counts the connections to each provider, because many allow only one. A channel takes one for as long as it plays,
/// and a film only while the next part of it is read.
/// </summary>
public sealed class Lines
{
    /// <summary>For providers that do not say how many they allow.</summary>
    private const int Usual = 4;

    private readonly ConcurrentDictionary<(Guid, int), SemaphoreSlim> _free = new();

    /// <summary>Waits until the provider takes another connection.</summary>
    /// <param name="login">The login.</param>
    /// <param name="patience">How long.</param>
    /// <param name="cancellation">Stops it.</param>
    /// <returns>To be disposed when the connection is closed. Null if there was none in time.</returns>
    public async Task<IDisposable?> Take(TvLogin login, TimeSpan patience, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(login);
        var count = login.Connections > 0 ? login.Connections : Usual;
        // Another number is another count. What was taken before goes back to where it was.
        var free = _free.GetOrAdd((login.Id, count), key => new SemaphoreSlim(key.Item2));
        return await free.WaitAsync(patience, cancellation).ConfigureAwait(false) ? new Line(free) : null;
    }

    private sealed class Line(SemaphoreSlim free) : IDisposable
    {
        private SemaphoreSlim? _free = free;

        public void Dispose() => Interlocked.Exchange(ref _free, null)?.Release();
    }
}
