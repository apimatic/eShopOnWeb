namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>POST /api/subscriptions and POST /api/subscriptions/{id}/switch</summary>
public class PlanHandleRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>POST /api/admin/plans. <c>Price</c> is the monthly price in the site's main currency (major units).</summary>
public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

/// <summary>PUT /api/admin/subscriptions/{id}/next-billing-date; Date is YYYY-MM-DD.</summary>
public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}
