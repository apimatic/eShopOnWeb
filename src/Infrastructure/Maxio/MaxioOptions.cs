using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret: user-secrets / environment / secret store, never a file).</summary>
    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    [Required(AllowEmptyStrings = false)]
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the plans on offer.</summary>
    [Required(AllowEmptyStrings = false)]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioOptions o) =>
        !string.IsNullOrWhiteSpace(o.ApiKey)
        && !string.IsNullOrWhiteSpace(o.Subdomain)
        && !string.IsNullOrWhiteSpace(o.ProductFamilyHandle)
        && (string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _));
}
