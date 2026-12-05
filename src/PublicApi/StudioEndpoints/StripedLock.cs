using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Serialises work for the same key inside this process (a fixed number of locks, so memory never grows).
/// It only narrows the race between two requests on one instance; the studio data is always re-read afterwards.
/// </summary>
public static class Locks
{
    private static readonly SemaphoreSlim[] Stripes = CreateStripes();

    private static SemaphoreSlim[] CreateStripes()
    {
        var s = new SemaphoreSlim[256];
        for (var i = 0; i < s.Length; i++) s[i] = new SemaphoreSlim(1, 1);
        return s;
    }

    public static async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        var stripe = Stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Stripes.Length];
        await stripe.WaitAsync(ct);
        return new Releaser(stripe);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _s;
        public Releaser(SemaphoreSlim s) => _s = s;
        public void Dispose() => Interlocked.Exchange(ref _s, null)?.Release();
    }
}
