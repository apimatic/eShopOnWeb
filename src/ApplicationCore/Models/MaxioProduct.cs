namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>Minimal projection of a Maxio Product (Advanced Billing plan).</summary>
public sealed record MaxioProduct(
    long Id,
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    DateTimeOffset? ArchivedAt);
