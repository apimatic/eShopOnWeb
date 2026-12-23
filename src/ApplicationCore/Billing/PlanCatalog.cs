using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The plans read from the billing provider. <see cref="Truncated"/> is true when the read stopped at its
/// page cap, i.e. <see cref="Plans"/> may not be the whole catalog.
/// </summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);
