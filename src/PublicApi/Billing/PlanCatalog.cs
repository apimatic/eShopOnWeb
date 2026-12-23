using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <param name="IsTruncated">True when there were more plans than the paging cap allows.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsTruncated);
