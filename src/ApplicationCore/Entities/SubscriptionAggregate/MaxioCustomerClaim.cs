using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Owned claim that serialises "ensure a Maxio customer exists" for one eShopOnWeb user.
/// The user id is the primary key so a second claim is refused by the store itself,
/// including the in-memory provider used for local runs.
/// </summary>
public class MaxioCustomerClaim
{
    public string UserId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string State { get; set; } = ClaimStates.Pending;
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public static class ClaimStates
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";
    public const string Unknown = "Unknown";
}
