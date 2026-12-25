using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// Serialize same-enrollment requests in this host so a double-click can return the first result.
// Fixed stripes bound memory; the database key, not this lock, guards writes across hosts.
internal sealed class EnrollmentGate
{
    private readonly SemaphoreSlim[] _stripes = new SemaphoreSlim[256];

    public EnrollmentGate()
    {
        for (var i = 0; i < _stripes.Length; i++) _stripes[i] = new SemaphoreSlim(1, 1);
    }

    public SemaphoreSlim For(string reference) => _stripes[(uint)reference.GetHashCode(StringComparison.Ordinal) % _stripes.Length];
}
