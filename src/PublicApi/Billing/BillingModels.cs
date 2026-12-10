using System;
using System.Collections.Generic;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>One call into the billing service: who asked (from the JWT), the input and the request's cancellation.</summary>
public sealed record Call<T>(string Caller, T Input, CancellationToken Ct);

public sealed record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId);
public sealed record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public sealed record SubscribeRequest(string? PlanHandle);
public sealed record SwitchPlanRequest(string? PlanHandle);
public sealed record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? CatalogBrandId);
public sealed record CurrencyPriceRequest(string? Currency, decimal? Price);
public sealed record NextBillingDateRequest(string? Date);

public sealed record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, string? Warning = null);

public sealed record UsageEntryDto(string? Memo, string? Quantity, DateTimeOffset? CreatedAt);
public sealed record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages, bool Truncated);
public sealed record DailyUsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public sealed record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
public sealed record NextBillingDateResponse(int SubscriptionId, DateTimeOffset NextBillingAt);
