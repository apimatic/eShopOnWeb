using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, long? PriceInCents, string? Brand);

public record PlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, bool Paid, long? BalanceInCents, string? PlanHandle, string? PlanName,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, string? Memo, DateTimeOffset? CreatedAt, string? Quantity);

public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName, bool Truncated,
    List<UsageEntryDto> Usages);

public record UsageResponse(int SubscriptionId, string Date, string Note, List<ComponentUsageDto> Components);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, string? Description);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
public record PlanCreatedDto(int Id, string? Handle, string? Name, long? PriceInCents, string Brand);
public record CurrencyPriceDto(int PlanId, string Currency, string? FormattedPrice);
