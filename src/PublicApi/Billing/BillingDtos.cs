using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Handle { get; set; } = "";
    public string Brand { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal MonthlyPrice => PriceInCents / 100m;
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? BalanceInCents { get; set; }
    /// <summary>true when the shopper owes nothing on the subscription, false when money is still owed.</summary>
    public bool Paid { get; set; }
    public System.DateTimeOffset? NextBillingAt { get; set; }
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

public class UsageEntryDto
{
    public int ComponentId { get; set; }
    public string? ComponentName { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public int Entries { get; set; }
}

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public List<UsageEntryDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public double? Price { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
}
