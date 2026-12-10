using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, int BrandId, string BrandName);

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchRequest { public string? PlanHandle { get; set; } }

public record SubscriptionDto(int SubscriptionId, string State, string? PlanHandle, int? PlanId, string? PlanName, long BalanceInCents, bool Paid, string PaidBasis,
    DateTimeOffset? CanceledAt, DateTimeOffset? NextBillingAt);

public record UsageRecordDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);
public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity, bool Truncated, List<UsageRecordDto> Records);
public record UsageResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components);

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class NextBillingDateRequest { public string? Date { get; set; } }
