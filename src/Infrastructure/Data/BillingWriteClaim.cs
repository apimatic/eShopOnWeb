using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class BillingWriteClaim
{
    public string Id { get; init; } = string.Empty;
    public string Reference { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public int? ProviderId { get; set; }
}
