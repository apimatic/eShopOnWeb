using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Plans">The plans on offer.</param>
/// <param name="IsComplete">False when the provider holds more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);
