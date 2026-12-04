namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to the billing provider. The primary key
/// is the claim key, so the store itself refuses a second claim for the same write.
/// </summary>
public class BillingClaim
{
    private BillingClaim() { }

    public BillingClaim(string key, string reference)
    {
        Key = key;
        Reference = reference;
    }

    public string Key { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
}
