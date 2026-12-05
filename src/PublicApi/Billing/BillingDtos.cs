using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record BrandRef(long? Id, string? Handle, string? Name);

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, decimal? Price, int? Interval,
    string? IntervalUnit, BrandRef? Brand);

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId) : base(correlationId) { }
    public PlanDto? Plan { get; set; }
}

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid,
    long BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, bool? ComponentsCarriedOver = null);

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, bool Truncated);

public class UsageResponse : BaseResponse
{
    public UsageResponse(Guid correlationId) : base(correlationId) { }
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public List<ComponentUsageDto> Components { get; set; } = new();
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
}
