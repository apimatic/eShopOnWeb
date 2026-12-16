using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class BillingOperationClaim
{
    public string Operation { get; set; } = string.Empty;
    public string CallerKey { get; set; } = string.Empty;
    public string RequestToken { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
