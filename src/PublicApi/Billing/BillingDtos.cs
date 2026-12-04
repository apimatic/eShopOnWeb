using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, int? BrandId, string? Brand, decimal MonthlyPrice, string? Currency,
    IReadOnlyList<CurrencyPriceDto>? CurrencyPrices = null);

public record CurrencyPriceDto(string Currency, string? FormattedPrice);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool? Paid, long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, DateTimeOffset? CreatedAt);

public record UsageEntryDto(long? Id, string ComponentHandle, int? ComponentId, decimal? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record UsageDayResponse(int SubscriptionId, string Date, IReadOnlyList<UsageEntryDto> Usage, bool Truncated);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
