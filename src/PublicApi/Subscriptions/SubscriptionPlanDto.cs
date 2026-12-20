namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string PricePointHandle { get; set; } = string.Empty;
    public long InitialChargeInCents { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool RequiresPaymentMethod => RequireCreditCard ?? false;
    public bool IsDefault { get; set; }
}
