namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public class SwitchPlanRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

public class CreatePlanRequest : BaseRequest
{
    public string Name { get; set; } = string.Empty;
    public decimal? MonthlyPrice { get; set; }
    public long? MonthlyPriceInCents { get; set; }
    public int BrandId { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string Currency { get; set; } = string.Empty;
    public decimal? Price { get; set; }
    public int? PriceInCents { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string Date { get; set; } = string.Empty;
}
