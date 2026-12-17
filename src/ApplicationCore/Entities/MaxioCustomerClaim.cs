using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public static class MaxioClaimStates
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}

public class MaxioCustomerClaim
{
    public string UserId { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string State { get; set; } = MaxioClaimStates.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
