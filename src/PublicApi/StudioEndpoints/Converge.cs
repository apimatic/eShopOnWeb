using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record: callers of one key take turns in
/// this process, a record found is the success, otherwise write, and after a provider failure re-find.
/// The turns are a fixed set of stripes, so nothing grows over a weeks-long run and nothing outlives a request.
/// A <c>find</c>/<c>write</c> must never call <c>Once</c> again (two keys can share a stripe).
/// </summary>
public sealed class Converge
{
    private readonly SemaphoreSlim[] _stripes = CreateStripes(256);

    private static SemaphoreSlim[] CreateStripes(int n)
    {
        var s = new SemaphoreSlim[n];
        for (var i = 0; i < n; i++) s[i] = new SemaphoreSlim(1, 1);
        return s;
    }

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var hash = (uint)StringComparer.Ordinal.GetHashCode(key);
        var turn = _stripes[hash % _stripes.Length];
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (ProviderException)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
