using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Application-side claim linking an eShopOnWeb user to a Maxio subscription for one plan.
/// The composite primary key (UserId + PlanHandle) is the duplicate-prevention claim: the store
/// refuses a second claim for the same user+plan before any Maxio call is made, so a
/// double-click can never create two subscriptions. Reference is the deterministic Maxio
/// subscription reference sent on create (also the reconciliation key for ambiguous outcomes).
/// MaxioSubscriptionId stays null while the subscription leg is in flight or its outcome is
/// unknown (see the Maxio settlement logic in MaxioSubscriptionService).
/// </summary>
public class MaxioSubscriptionClaim : IAggregateRoot
{
    public string UserId { get; set; }

    public string PlanHandle { get; set; }

    public string Reference { get; set; }

    public int? MaxioSubscriptionId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}