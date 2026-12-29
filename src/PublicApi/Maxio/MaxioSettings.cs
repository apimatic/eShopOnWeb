namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio:ApiKey — Basic-auth username (the password half is the constant "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio:Subdomain — the Maxio site; ignored when BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Maxio:ProductFamilyHandle — the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Maxio:BaseUrl — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio:PaymentCollectionMethod — optional (remittance | invoice | automatic | prepaid; default remittance).
    /// Plans need no card on file, so signup must not collect by card: remittance is valid on Relationship
    /// Invoicing sites, invoice on statement-based sites.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Total time budget for one inbound request that talks to Maxio.</summary>
    public int CallBudgetSeconds { get; set; } = 30;
}
