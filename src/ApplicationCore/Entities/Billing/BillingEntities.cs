namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>Maps a shop user (JWT name) to the Maxio customer created for them.</summary>
public class MaxioCustomerLink
{
    public string UserName { get; set; } = string.Empty;
    public int? CustomerId { get; set; }
}

/// <summary>
/// Which shop user owns which Maxio subscription. Composite key (UserName, PlanHandle) is also the
/// claim that stops a shopper subscribing twice to the same plan concurrently.
/// </summary>
public class SubscriptionOwnership
{
    public string UserName { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string ClaimReference { get; set; } = string.Empty;
    public int? SubscriptionId { get; set; }
    public bool Unknown { get; set; }
}

public class PlanCreationClaim
{
    public string Handle { get; set; } = string.Empty;
}

public class CurrencyPriceClaim
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
}
