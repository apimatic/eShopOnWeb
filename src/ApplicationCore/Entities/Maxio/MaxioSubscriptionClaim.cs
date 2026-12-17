using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Maxio;

public class MaxioSubscriptionClaim
{
    public string Reference { get; set; } = string.Empty;

    public string UserReference { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public int MaxioCustomerId { get; set; }

    public int? MaxioSubscriptionId { get; set; }

    public MaxioClaimStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
