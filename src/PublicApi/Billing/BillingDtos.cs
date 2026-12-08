using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, string? Brand);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, long BalanceInCents, bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string Quantity);
public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName, decimal Total, IReadOnlyList<UsageEntryDto> Entries);
public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
