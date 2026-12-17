namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public sealed class SubscriptionPlan
{
    public long Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public int? ExpirationInterval { get; init; }
    public string? ExpirationIntervalUnit { get; init; }
    public bool RequestCreditCard { get; init; }
    public bool RequireCreditCard { get; init; }
    public bool Taxable { get; init; }
    public long? ProductPricePointId { get; init; }
    public string? ProductPricePointName { get; init; }
    public string? ProductPricePointHandle { get; init; }
    public string? ProductFamilyHandle { get; init; }
}
