using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="IsTruncated">True when the provider holds more plans than were read.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
