using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int? BrandId, string? Brand);
public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);
public record ComponentUsageDto(int ComponentId, string? Name, string? Unit, long Total, bool Truncated, IReadOnlyList<UsageEntryDto> Entries);
public record UsageDayResponse(int SubscriptionId, string Date, bool Truncated, IReadOnlyList<ComponentUsageDto> Components);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice);
public record NextBillingDateRequest(DateOnly? Date);
public record NextBillingDateResponse(SubscriptionDto Subscription, DateOnly NextBillingDate, bool WillBill);
