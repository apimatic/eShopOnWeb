using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed record MaxioProductFamily(
    long Id,
    string Name,
    string Handle,
    DateTimeOffset? ArchivedAt);
