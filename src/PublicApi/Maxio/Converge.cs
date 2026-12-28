using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles repeats, races and dropped calls against what the provider holds now.
/// Callers of one key take turns inside this process; nothing is kept per key (a fixed set of locks shared by hash).
/// Across processes the find-then-write and the re-find after a refusal are what converge.
/// </summary>
public sealed class Converge
{
    private readonly SemaphoreSlim[] _turns =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_turns.Length)];
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await find(ct).ConfigureAwait(false) is { } held) return held;
            try
            {
                return await write(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || ex is ApiException api && (int)api.StatusCode is >= 400 and < 500
                                       || ex is ResponseDeserializationException)
            {
                if (await find(ct).ConfigureAwait(false) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
