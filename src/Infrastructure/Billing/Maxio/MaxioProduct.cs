using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed record MaxioProduct(
    long Id,
    string Name,
    string Handle,
    string? Description,
    int PriceInCents,
    int Interval,
    string IntervalUnit,
    long? ProductPricePointId,
    string? ProductPricePointHandle,
    long? DefaultProductPricePointId,
    bool RequireCreditCard,
    bool RequestCreditCard,
    bool Taxable,
    DateTimeOffset? ArchivedAt);
