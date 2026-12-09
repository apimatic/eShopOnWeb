using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) { Status = status; }
}

public record PlanDto(int Id, string Handle, string Name, string? Brand, int CatalogBrandId, decimal Price, string? Currency, string Interval);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle, string? Currency);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? CatalogBrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

public record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, string? Currency,
    long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt,
    bool Paid, bool PaidCheckTruncated);

public record UsageEntryDto(long? Id, string? Memo, DateTimeOffset? CreatedAt, decimal Quantity);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal Total, IReadOnlyList<UsageEntryDto> Entries, bool Truncated);
public record UsageResponseDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(string? Currency, double? Price);
public record CurrencyPricesResponseDto(int PlanId, string Handle, IReadOnlyList<CurrencyPriceDto> CurrencyPrices);
