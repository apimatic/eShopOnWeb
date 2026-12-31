namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A claim is inserted before an external write and retained while its outcome is uncertain.
public class BillingWriteClaim
{
    public string Key { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public bool Completed { get; set; }
}
