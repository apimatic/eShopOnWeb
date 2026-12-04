using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal MonthlyPrice { get; set; }
    public string Brand { get; set; } = "";
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the read cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>true when nothing is owed on the subscription; false when money is still owed. Only set on the subscription page.</summary>
    public bool? Paid { get; set; }
    public string? NextBillingDate { get; set; }
}

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchPlanRequest { public string? PlanHandle { get; set; } }

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Unit { get; set; }
    public decimal Quantity { get; set; }
}

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public List<UsageComponentDto> Components { get; set; } = new();
    /// <summary>True when the usage read was cut short by the page cap.</summary>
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

public class CurrencyPriceResponse
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
}

public class NextBillingDateRequest { public string? Date { get; set; } }
