using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval,
    string? IntervalUnit, bool? RequiresPaymentMethod);

public record PlanListDto(List<PlanDto> Plans, bool IsComplete);

public record SubscriptionDto(int? Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? State,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt);
