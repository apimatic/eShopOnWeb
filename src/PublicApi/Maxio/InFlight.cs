using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Overlapping requests with the same key share one running call and its answer.
/// An entry lives only while its call runs, so memory stays flat and a later request is new work.
/// </summary>
public sealed class InFlight
{
    private readonly ConcurrentDictionary<string, Task> _running = new();

    public Task<T> Share<T>(string key, Func<Task<T>> call)
    {
        var mine = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _running.GetOrAdd(key, mine.Task);
        if (running != mine.Task) return (Task<T>)running;
        _ = Run();
        return mine.Task;

        async Task Run()
        {
            try { mine.SetResult(await call()); }
            catch (Exception ex) { mine.SetException(ex); }
            finally { _running.TryRemove(new KeyValuePair<string, Task>(key, mine.Task)); }
        }
    }
}
