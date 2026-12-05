using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public record PlanDto(int PlanId, string? Handle, string? Name, string? Brand, decimal? MonthlyPrice, string? Currency, int? Interval, string? IntervalUnit);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int SubscriptionId,
    string? State,
    bool Paid,
    decimal BalanceDue,
    int? PlanId,
    string? PlanHandle,
    string? PlanName,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    string? Note);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, string? Kind, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries, bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? Price, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceResponse(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateResponse(int SubscriptionId, string State, string NextBillingDate);
