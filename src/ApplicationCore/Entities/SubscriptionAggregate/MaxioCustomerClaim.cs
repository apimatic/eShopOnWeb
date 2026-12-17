using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public class MaxioCustomerClaim
{
    public string Reference { get; set; } = string.Empty;
    public string Status { get; set; } = MaxioClaimStatuses.Pending;
    public int? MaxioCustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public static class MaxioClaimStatuses
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}

