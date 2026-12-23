using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Process-wide admission control for calls to Maxio (register as a singleton). Maxio limits a site by
/// concurrency rather than rate - at most 4 calls are processed at once and anything above that queues on
/// their side - and expects clients to pause when they receive 429 Too Many Requests.
/// </summary>
public sealed class MaxioRequestGate
{
    private readonly SemaphoreSlim _slots;
    private long _pausedUntilUtcTicks;

    public MaxioRequestGate(IOptions<MaxioOptions> options)
    {
        var slots = Math.Clamp(options.Value.MaxConcurrentRequests, 1, 64);
        _slots = new SemaphoreSlim(slots, slots);
    }

    /// <summary>Waits for a free call slot; dispose the result when the call has completed.</summary>
    /// <exception cref="BillingException">Calls are paused because Maxio recently throttled us.</exception>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        ThrowIfPaused();
        await _slots.WaitAsync(cancellationToken);
        try
        {
            ThrowIfPaused();
        }
        catch
        {
            _slots.Release();
            throw;
        }

        return new Slot(_slots);
    }

    /// <summary>Stops admitting calls for <paramref name="duration"/>.</summary>
    public void Pause(TimeSpan duration)
    {
        var until = DateTime.UtcNow.Add(duration).Ticks;
        long current;
        while ((current = Interlocked.Read(ref _pausedUntilUtcTicks)) < until &&
               Interlocked.CompareExchange(ref _pausedUntilUtcTicks, until, current) != current)
        {
        }
    }

    private void ThrowIfPaused()
    {
        var remaining = new DateTime(Interlocked.Read(ref _pausedUntilUtcTicks), DateTimeKind.Utc) - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            throw new BillingException(BillingErrorKind.RateLimited,
                "The billing provider is limiting requests. Please try again later.", retryAfter: remaining);
        }
    }

    private sealed class Slot : IDisposable
    {
        private SemaphoreSlim? _slots;

        public Slot(SemaphoreSlim slots) => _slots = slots;

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
