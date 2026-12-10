using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, int BrandId, string Brand);

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when a page cap cut the listing short.</summary>
    public bool Truncated { get; set; }
}

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? CatalogBrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>true when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public decimal BalanceDue { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public decimal Quantity { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
}

public record UsageEntryDto(long? Id, decimal Quantity, DateTimeOffset? CreatedAt, string? Memo);

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();
    /// <summary>True when a page cap cut the usage listing short.</summary>
    public bool Truncated { get; set; }
}

public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice);
