using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the "Maxio" configuration section. Values come from user-secrets / environment, never from committed files.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey).</summary>
    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (Maxio:Subdomain).</summary>
    [Required(AllowEmptyStrings = false)]
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family offering the plans (Maxio:ProductFamilyHandle).</summary>
    [Required(AllowEmptyStrings = false)]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address override, used verbatim when set (Maxio:BaseUrl).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt HTTP timeout in seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for one endpoint call, across all provider calls, in seconds.</summary>
    public int CallBudgetSeconds { get; set; } = 30;
}
