namespace Microsoft.eShopWeb.Infrastructure.Identity;

using System;

/// <summary>
/// Local claim and provider mapping for the one Maxio customer associated with an eShop user.
/// </summary>
public sealed class MaxioCustomerClaim
{
    public string UserId { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? CustomerId { get; set; }
    public bool IsComplete { get; set; }
    public DateTime? LastCheckedAtUtc { get; set; }
}
