using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Settles repeats, races and dropped calls against the provider's own record: callers of one key take turns
/// in this process, a record found is the success, otherwise write, and after a refusal or an unknown outcome
/// look again before reporting failure. A fixed set of striped locks keeps memory bounded: no per-key entry
/// is ever kept, so nothing grows per user or per order.
/// </summary>
public sealed class Converge
{
    private const int Stripes = 64;
    private readonly SemaphoreSlim[] _turns = CreateStripes();

    private static SemaphoreSlim[] CreateStripes()
    {
        var a = new SemaphoreSlim[Stripes];
        for (var i = 0; i < a.Length; i++) a[i] = new SemaphoreSlim(1, 1);
        return a;
    }

    private SemaphoreSlim TurnFor(string key) => _turns[(uint)StringComparer.Ordinal.GetHashCode(key) % Stripes];

    /// <summary>Runs <paramref name="body"/> exclusively among everything hashing to the same stripe as <paramref name="key"/>. Do not nest.</summary>
    public async Task<T> Exclusive<T>(string key, Func<Task<T>> body, CancellationToken ct)
    {
        var turn = TurnFor(key);
        await turn.WaitAsync(ct);
        try { return await body(); }
        finally { turn.Release(); }
    }

    /// <summary>
    /// Re-runs a PayPal write once, with the very same request id, when the first attempt's outcome is unknown (timeout, dropped
    /// connection, provider 5xx): PayPal returns the original result if it had acted, so this can never act twice.
    /// </summary>
    public static async Task<T> WithReplay<T>(Func<Task<T>> write)
    {
        try { return await write(); }
        catch (PaymentException ex) when (ex.OutcomeUnknown) { return await write(); }
    }

    /// <summary>find, then write, then on refusal or unknown outcome find again. Run it inside <see cref="Exclusive{T}"/>; it takes no lock itself.</summary>
    public static async Task<T> Once<T>(Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        if (await find(ct) is { } done) return done;
        try
        {
            return await write(ct);
        }
        catch (PaymentException ex) when (ex.OutcomeUnknown || ex.StatusCode is >= 400 and < 500 and not 401 and not 403)
        {
            if (await find(ct) is { } landed) return landed;
            throw;
        }
    }
}
