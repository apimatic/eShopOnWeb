namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Maps an application user (Identity user id) to its Maxio customer.
/// The primary key doubles as the claim that stops two requests creating two Maxio customers for one user.
/// </summary>
public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    /// <summary>Null while the Maxio customer is being created.</summary>
    public int? MaxioCustomerId { get; set; }

    public System.DateTime ClaimedAtUtc { get; set; } = System.DateTime.UtcNow;
}

/// <summary>
/// Ownership of a Maxio subscription by an application user. The (UserId, PlanHandle) primary key doubles as the
/// claim that stops a user subscribing to the same plan twice at the same time.
/// </summary>
public class MaxioSubscriptionLink
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Sent to Maxio as the subscription reference so an unknown outcome can be looked up again.</summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>Null until Maxio has confirmed the subscription.</summary>
    public int? MaxioSubscriptionId { get; set; }

    public System.DateTime ClaimedAtUtc { get; set; } = System.DateTime.UtcNow;
}

/// <summary>Claim for creating a plan (Maxio product); the key is the plan handle derived from name and brand.</summary>
public class MaxioPlanClaim
{
    public string PlanHandle { get; set; } = string.Empty;
    public int? MaxioProductId { get; set; }

    public System.DateTime ClaimedAtUtc { get; set; } = System.DateTime.UtcNow;
}

/// <summary>Claim for pricing a plan in one currency.</summary>
public class MaxioCurrencyPriceClaim
{
    public int MaxioProductId { get; set; }
    public string Currency { get; set; } = string.Empty;
}
