using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Callers of one key take turns inside this process; state held by PayPal/DB settles the rest.</summary>
public sealed class KeyedLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<IDisposableTurn> EnterAsync(string key, CancellationToken ct = default)
    {
        var sem = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        return new Turn(sem);
    }

    public interface IDisposableTurn : System.IDisposable { }

    private sealed class Turn : IDisposableTurn
    {
        private SemaphoreSlim? _s;
        public Turn(SemaphoreSlim s) { _s = s; }
        public void Dispose() => Interlocked.Exchange(ref _s, null)?.Release();
    }
}
