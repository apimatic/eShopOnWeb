using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Serializes subscribe operations per eShopOnWeb user inside this process. Maxio is the
/// system of record; this gate plus deterministic customer/subscription references makes a
/// double-click safe within an instance. Other instances are covered by the read-before-write
/// and duplicate-recovery logic in <see cref="SubscriptionService"/>.
/// </summary>
public sealed class SubscriptionCoordinator
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public SemaphoreSlim GetGate(string userKey) => _gates.GetOrAdd(userKey, _ => new SemaphoreSlim(1, 1));
}
