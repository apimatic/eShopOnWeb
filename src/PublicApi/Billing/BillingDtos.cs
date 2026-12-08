using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Currency { get; set; }
    public int BrandId { get; set; }
    public string? Brand { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = "";
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public System.DateTimeOffset? NextBillingAt { get; set; }
    /// <summary>true when nothing is owed; only set on the subscription page.</summary>
    public bool? Paid { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
}

public class UsageEntryDto
{
    public long Id { get; set; }
    public System.DateTimeOffset RecordedAt { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
}

public class UsageDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public bool Complete { get; set; } = true;
    public List<UsageComponentDto> Components { get; set; } = new();
}

public record SubscribeRequestBody(string? PlanHandle);
public record SwitchRequestBody(string? PlanHandle);
public record CreatePlanRequestBody(string? Name, decimal Price, int BrandId, string? Description);
public record CurrencyPriceRequestBody(string? Currency, decimal Price);
public record NextBillingDateRequestBody(string? Date);
