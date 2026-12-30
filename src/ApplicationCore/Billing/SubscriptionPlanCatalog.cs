using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The plans currently offered.
/// </summary>
/// <param name="Plans">The plans read from the billing system.</param>
/// <param name="Truncated">
/// True when the read stopped at its safety cap before the billing system reported the end of the list —
/// <see cref="Plans"/> is then incomplete, and the absence of a handle from it proves nothing.
/// </param>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated)
{
    public SubscriptionPlan? Find(string handle) =>
        Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
}
