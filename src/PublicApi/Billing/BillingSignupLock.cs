using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingSignupLock
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public SemaphoreSlim ForCustomer(string reference)
    {
        var index = (uint)StringComparer.Ordinal.GetHashCode(reference) % _locks.Length;
        return _locks[index];
    }
}
