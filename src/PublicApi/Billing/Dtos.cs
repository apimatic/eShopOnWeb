using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string? Currency, string Brand, int BrandId);

public record PlanListResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string? PlanHandle, string? PlanName, string? State, bool Paid, bool PaidIsPartial,
    long? BalanceInCents, DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);

public record UsageComponentDto(int ComponentId, string? Name, string? Unit, decimal Total, List<UsageEntryDto> Entries);

public record UsageDto(string Date, string Note, List<UsageComponentDto> Components, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, string? FormattedPrice, double? Price);

public record NextBillingDateRequest(DateOnly? Date);
