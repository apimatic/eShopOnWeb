namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
}

public sealed class SubscriptionActionRequest
{
    public int SubscriptionId { get; set; }
}

public sealed class SwitchPlanRequest
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
}

public sealed class UsageRequest
{
    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
}

public sealed class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public decimal Price { get; set; }
    public int? MonthlyPriceInCents { get; set; }
    public int? PriceInCents { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public sealed class CurrencyPriceRequest
{
    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public decimal Price { get; set; }
    public int? PriceInCents { get; set; }
}

public sealed class NextBillingDateRequest
{
    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
}
