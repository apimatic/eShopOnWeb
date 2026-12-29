using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio" configuration section. Secrets (ApiKey) come from user-secrets / environment only.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public static ValidationResult? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            return new ValidationResult("Maxio:ApiKey is not configured (use user-secrets or the Maxio__ApiKey environment variable).");
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle))
            return new ValidationResult("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(s.Subdomain))
                return new ValidationResult("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).");
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new ValidationResult("Maxio:BaseUrl must be an absolute http(s) URL.");
        }
        return ValidationResult.Success;
    }
}
