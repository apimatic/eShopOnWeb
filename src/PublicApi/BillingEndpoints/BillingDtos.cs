using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A business refusal that the endpoint answers as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, string? Brand);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    string? State,
    bool Paid,
    decimal BalanceDue,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record UsageEntryDto(int ComponentId, string? ComponentName, string? UnitName, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record UsageDayResponse(int SubscriptionId, string Date, IReadOnlyList<UsageEntryDto> Usages, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);
