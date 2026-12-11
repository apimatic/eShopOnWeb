using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio" configuration section. Nothing here has a default value.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioSettings s, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(s.ApiKey)) error = "Maxio:ApiKey is not configured";
        else if (string.IsNullOrWhiteSpace(s.Subdomain)) error = "Maxio:Subdomain is not configured";
        else if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) error = "Maxio:ProductFamilyHandle is not configured";
        else if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
                 !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            error = "Maxio:BaseUrl must be an absolute http(s) URL when set";
        return error is null;
    }
}
