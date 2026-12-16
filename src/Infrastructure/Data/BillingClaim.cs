using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class BillingClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
