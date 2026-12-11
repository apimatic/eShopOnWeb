using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// App-owned claim that a user is subscribing (or has subscribed). The primary key is the user id, so the store
/// itself refuses a second concurrent subscribe by the same user before anything is sent to the billing system.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    public const string PendingStatus = "Pending";
    public const string ActiveStatus = "Active";

    public string UserId { get; set; } = string.Empty;
    public string Status { get; set; } = PendingStatus;
    public string PlanHandle { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
