namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan, as listed by GET /api/plans.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }

    /// <summary>Id of a brand in the shop's catalog (GET /api/catalog-brands).</summary>
    public int BrandId { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>YYYY-MM-DD, or a timestamp with an offset.</summary>
    public string? NextBillingDate { get; set; }
}
