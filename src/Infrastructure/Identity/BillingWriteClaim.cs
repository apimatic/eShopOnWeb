namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A permanent pre-write claim. Provider state, rather than this row, is the billing record.
public class BillingWriteClaim
{
    public string Key { get; set; } = string.Empty;
}
