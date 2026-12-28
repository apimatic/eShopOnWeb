using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Makes a repeated / racing / dropped write converge on what the user holds at the provider.
/// One singleton; keeps only a fixed set of locks (nothing per user or per key).
/// </summary>
public sealed class Converge
{
    private const int RefindLooks = 3;
    private static readonly TimeSpan RefindGap = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim[] _turns =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_turns.Length)];
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } held) return held;
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
            {
                // The provider may still be carrying out the first attempt: look a few times before conceding.
                for (var look = 0; look < RefindLooks; look++)
                {
                    if (look > 0) await Task.Delay(RefindGap, ct);
                    if (await find(ct) is { } landed) return landed;
                }
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
