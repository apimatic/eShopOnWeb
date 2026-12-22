using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Duplicate-claim row for the Maxio <c>CreateSubscription</c> write.
/// Composite primary key (user id + product handle): the store refuses a second
/// claim for the same user/plan before any Maxio call is made.
/// <see cref="Reference"/> is generated before the SDK call and sent to Maxio as the
/// subscription reference, so an ambiguous (connection-failed) write can be settled by
/// re-reading the provider with <c>FindSubscription(Reference)</c>.
/// </summary>
public class MaxioSubscriptionClaim
{
    public string UserId { get; set; } = null!;

    public string ProductHandle { get; set; } = null!;

    public string Reference { get; set; } = null!;

    public int? MaxioSubscriptionId { get; set; }

    public string? State { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}