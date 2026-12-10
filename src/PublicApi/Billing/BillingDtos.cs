using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, long PriceInCents,
    int? Interval, string? IntervalUnit, string? Brand, int? BrandId);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid,
    long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt, IReadOnlyList<string> Warnings);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? ComponentHandle, string? Name,
    IReadOnlyList<UsageEntryDto> Usages, decimal TotalQuantity);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchPlanRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}
public class CurrencyPriceRequest { public string? Currency { get; set; } public decimal? Price { get; set; } }
public class NextBillingDateRequest { public string? Date { get; set; } }
