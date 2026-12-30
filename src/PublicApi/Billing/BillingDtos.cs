using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal Price, string Interval, string Brand);

public record PlanListResponse(List<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool Paid,
    DateTimeOffset? NextBillingAt);

public record UsageEntryDto(DateTimeOffset? Time, string? Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? ComponentName, decimal Total, bool TotalIncomplete,
    List<UsageEntryDto> Entries, bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components);

public record CreatePlanRequest(string? Name, decimal? Price, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);
