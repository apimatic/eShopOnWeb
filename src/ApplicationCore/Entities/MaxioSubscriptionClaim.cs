using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public sealed class MaxioSubscriptionClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string SiteKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string MaxioReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public string Status { get; set; } = "Pending";
    public Guid Version { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
