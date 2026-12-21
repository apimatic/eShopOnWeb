namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Account details a shopper enters for one debt. Any of the three may be sent.</summary>
public class DebtDetailsInput
{
    public string? AccountNumber { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    /// <summary><c>MM/YYYY</c>.</summary>
    public string? CardExpiry { get; set; }
}

public class BillingAddressInput
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }

    /// <summary>Two-letter US state code.</summary>
    public string? State { get; set; }

    /// <summary><c>12345</c> or <c>12345-6789</c>.</summary>
    public string? Zip { get; set; }
}
