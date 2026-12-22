using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Duplicate-prevention claim for Maxio subscription enrolment.
/// One row per eShopOnWeb user (primary key = username): the row is inserted BEFORE any
/// Maxio write, so the store itself refuses a second concurrent subscribe for the same user.
/// <see cref="SubscriptionReference"/> is the reconciliation key sent to Maxio on
/// CreateSubscription and searched by FindSubscription when a write's outcome is unknown.
/// </summary>
public class MaxioSubscriptionClaim : IAggregateRoot
{
    /// <summary>
    /// The eShopOnWeb username (JWT name claim) — primary key of the claim.
    /// </summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>
    /// Our generated reference for the subscription, sent to Maxio as the subscription's
    /// reference and used to reconcile ambiguous write outcomes.
    /// </summary>
    public string SubscriptionReference { get; set; } = string.Empty;

    /// <summary>
    /// Maxio customer id, recorded once the customer for this user is ensured.
    /// Null while the customer step is in flight or unsettled.
    /// </summary>
    public int? CustomerId { get; set; }

    /// <summary>
    /// Maxio subscription id, recorded once the subscription create is confirmed.
    /// Null while the subscription step is in flight, unsettled, or not yet reached.
    /// </summary>
    public int? SubscriptionId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}