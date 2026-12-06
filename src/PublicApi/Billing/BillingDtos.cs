using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string? Brand);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans);

public record SubscriptionDto(
    long SubscriptionId,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageItemDto(long? Id, int? ComponentId, string? ComponentHandle, string? Quantity, int? OverageQuantity, string? Memo, DateTimeOffset? CreatedAt);

public record UsageTotalDto(int? ComponentId, string? ComponentHandle, decimal Total);

public record UsageDayDto(long SubscriptionId, string Date, IReadOnlyList<UsageItemDto> Usages, IReadOnlyList<UsageTotalDto> Totals, bool Complete);

public record SubscribeRequest(string? PlanHandle);

public record SwitchRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateDto(long SubscriptionId, string? State, DateTimeOffset? NextBillingAt);
