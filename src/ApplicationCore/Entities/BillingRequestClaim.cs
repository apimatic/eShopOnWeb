using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A durable claim for a billing request, used to reject duplicate submissions
/// before they reach Maxio and to record the provider result for reconciliation.
/// </summary>
public class BillingRequestClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string CallerId { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public string? ProviderResult { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
