using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class MaxioConfiguration
{
    public const string SectionName = "Maxio";

    [Required(ErrorMessage = "Maxio:ApiKey is not configured.")]
    public string? ApiKey { get; set; }

    [Required(ErrorMessage = "Maxio:Subdomain is not configured.")]
    public string? Subdomain { get; set; }

    [Required(ErrorMessage = "Maxio:ProductFamilyHandle is not configured.")]
    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    public static bool IsValidBaseUrl(string? value)
    {
        return value is null
            || (Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }
}
