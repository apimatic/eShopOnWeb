using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The plans offered by the configured product family. <see cref="Truncated"/> is true when the
/// page-walk hit the service's page cap before a short page — the SDK's return type carries no page
/// metadata, so this flag is how the caller learns the answer was cut short.
/// </summary>
public record SubscriptionPlanListing(IReadOnlyList<SubscriptionPlanInfo> Plans, bool Truncated);