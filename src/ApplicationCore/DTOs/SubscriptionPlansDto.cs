using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.DTOs;

public sealed record SubscriptionPlansDto(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool IsTruncated);
