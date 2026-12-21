using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public static class ClaimState
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
}

/// <summary>
/// Durable claim, one row per eShopOnWeb user, taken before a Maxio customer is created.
/// The primary key (UserId) is what refuses a second concurrent claim.
/// </summary>
public class MaxioCustomerClaim
{
    public string UserId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string State { get; set; } = ClaimState.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Durable claim, one row per (user, plan handle), taken before a Maxio subscription is created.
/// Key format: "{userId}|{planHandle}".
/// </summary>
public class MaxioSubscriptionClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string State { get; set; } = ClaimState.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
