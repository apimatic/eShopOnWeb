using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. ApiKey comes from user-secrets / the environment, never from a repo file.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (Basic auth username).</summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ApiKey is not configured.")]
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:Subdomain is not configured.")]
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the offered plans.</summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ProductFamilyHandle is not configured.")]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt HTTP timeout, seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 20;

    /// <summary>Total budget for one eShop request, including every Maxio call and retry, seconds.</summary>
    public int RequestBudgetSeconds { get; set; } = 60;
}
