using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section. Nothing here has a hard-coded value.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain; required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}
