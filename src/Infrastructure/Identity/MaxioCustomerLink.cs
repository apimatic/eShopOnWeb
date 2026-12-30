using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string CustomerReference { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public int? CustomerId { get; set; }
    public string State { get; set; } = MaxioBillingClaimState.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class MaxioBillingClaimState
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
}
