using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The plans offered under the configured product family.
/// <see cref="Truncated"/> is true when the provider-side page loop hit its cap with a
/// full last page, meaning the list may have been cut short.
/// </summary>
public sealed record SubscriptionPlanList(
    IReadOnlyList<SubscriptionPlanInfo> Plans,
    bool Truncated);