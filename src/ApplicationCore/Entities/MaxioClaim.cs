using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class MaxioClaim
{
    public string Id { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public string UserReference { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;

    public string? PlanHandle { get; set; }

    public string Status { get; set; } = MaxioClaimStatus.Pending;

    public int? CustomerId { get; set; }

    public int? SubscriptionId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public static class MaxioClaimStatus
{
    public const string Pending = "Pending";

    public const string Completed = "Completed";

    public const string Unknown = "Unknown";
}
