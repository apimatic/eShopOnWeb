using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

/// <summary>
/// Duplicate-prevention claim for the Maxio subscription-create write. The composite primary
/// key (external user + product handle) is what refuses a second concurrent caller for the
/// same plan before it reaches the billing provider. <see cref="Reference"/> is the GUID sent
/// to Maxio as the subscription reference; it doubles as the correlation handle for
/// reconciling an unknown outcome (a connection failure after the provider may have acted).
/// </summary>
public class MaxioSubscriptionClaim
{
    /// <summary>The eShopOnWeb user's identity as carried by the JWT (the username).</summary>
    public string ExternalUserId { get; set; }

    /// <summary>The handle of the plan (Maxio product) being subscribed to.</summary>
    public string ProductHandle { get; set; }

    /// <summary>The app-supplied subscription reference GUID sent to Maxio.</summary>
    public string Reference { get; set; }

    /// <summary>The Maxio subscription id, recorded once known.</summary>
    public int? MaxioSubscriptionId { get; set; }

    public DateTimeOffset ClaimedUtc { get; set; }
}