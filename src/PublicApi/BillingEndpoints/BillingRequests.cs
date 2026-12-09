namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class SubscribeRequest
{
    /// <summary>Handle of the plan, as returned by GET /api/plans.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    /// <summary>Id of a brand in the shop catalog.</summary>
    public int? BrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    /// <summary>yyyy-MM-dd</summary>
    public string? Date { get; set; }
}
