using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim on a billing write, taken before the write reaches Maxio. The primary key is the claim:
/// the store refuses a second insert of the same key.
/// </summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
