using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Settles a repeat, a race or a dropped call against the provider's own record: callers of one key take turns
/// in this process; find by the key, else write; after a refusal or a dropped call find again.
/// Nothing is stored that could outlive the request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, (SemaphoreSlim Gate, int Users)> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var gate = Acquire(key);
        await gate.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (IsRefusalOrDrop(ex))
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            gate.Release();
            Release(key);
        }
    }

    public static bool IsRefusalOrDrop(Exception ex) =>
        ex is SdkConnectionException
        || ex is ResponseDeserializationException
        || (ex is ApiException api && (int)api.StatusCode >= 400);

    private SemaphoreSlim Acquire(string key)
    {
        lock (_turns)
        {
            var entry = _turns.TryGetValue(key, out var cur) ? (cur.Gate, cur.Users + 1) : (new SemaphoreSlim(1, 1), 1);
            _turns[key] = entry;
            return entry.Item1;
        }
    }

    private void Release(string key)
    {
        // Drop the entry once nobody waits, so the dictionary does not grow for weeks.
        lock (_turns)
        {
            if (_turns.TryGetValue(key, out var v))
            {
                if (v.Users <= 1) _turns.TryRemove(key, out _);
                else _turns[key] = (v.Gate, v.Users - 1);
            }
        }
    }
}
