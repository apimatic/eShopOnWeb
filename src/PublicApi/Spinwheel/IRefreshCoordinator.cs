using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Ensures at most one in-flight balance refresh per shopper. A retry while a
/// refresh is still running resumes the same Spinwheel request rather than
/// starting another one.
/// </summary>
public interface IRefreshCoordinator
{
    /// <summary>
    /// Returns the Spinwheel extRequestId of the shopper's active refresh, resuming an
    /// existing one when present, or starting a new one via <paramref name="starter"/>.
    /// The starter is invoked only when a new refresh is begun.
    /// </summary>
    Task<SpinwheelResult<string>> AcquireAsync(
        string shopperKey,
        Func<string, Task<SpinwheelResult<bool>>> starter,
        CancellationToken cancellationToken);

    /// <summary>Marks the shopper's refresh finished so the next request starts fresh.</summary>
    void Complete(string shopperKey);
}

public sealed class RefreshCoordinator : IRefreshCoordinator
{
    private sealed record ActiveRefresh(string ExtRequestId, DateTimeOffset StartedAt);

    // A refresh that never reports completion should not block the shopper forever.
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, ActiveRefresh> _active = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public async Task<SpinwheelResult<string>> AcquireAsync(
        string shopperKey,
        Func<string, Task<SpinwheelResult<bool>>> starter,
        CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(shopperKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_active.TryGetValue(shopperKey, out var current) &&
                DateTimeOffset.UtcNow - current.StartedAt < MaxAge)
            {
                return SpinwheelResult<string>.Ok(current.ExtRequestId);
            }

            var extRequestId = Guid.NewGuid().ToString();
            var started = await starter(extRequestId).ConfigureAwait(false);
            if (!started.IsSuccess)
            {
                return SpinwheelResult<string>.Fail(started.UpstreamStatusCode, started.Reason ?? "Unable to start refresh.");
            }

            _active[shopperKey] = new ActiveRefresh(extRequestId, DateTimeOffset.UtcNow);
            return SpinwheelResult<string>.Ok(extRequestId);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Complete(string shopperKey) => _active.TryRemove(shopperKey, out _);
}
