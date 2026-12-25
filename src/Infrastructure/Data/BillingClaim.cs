namespace Microsoft.eShopWeb.Infrastructure.Data;

// The primary key is the write reservation, not a copy of Maxio's billing state.
public sealed class BillingClaim
{
    public required string Key { get; init; }
    public int? ProviderId { get; set; }
}
