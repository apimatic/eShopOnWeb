using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Models;

/// <summary>
/// A page-bounded catalog read. Truncated is true when the page cap was reached, so a caller
/// never mistakes a partial catalog for the complete set.
/// </summary>
public sealed record SubscriptionCatalogResult(
    IReadOnlyList<SubscriptionPlanView> Plans,
    bool Truncated);
