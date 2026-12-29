using System.Collections.Generic;
using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio" configuration section. No values live in source or appsettings.</summary>
public class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Basic-auth username). Supply via user-secrets / environment / secret store.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; used to derive the API host unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult("Maxio:ApiKey is not configured.", new[] { nameof(ApiKey) });
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult("Maxio:ProductFamilyHandle is not configured.", new[] { nameof(ProductFamilyHandle) });
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                yield return new ValidationResult("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).", new[] { nameof(Subdomain) });
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            yield return new ValidationResult("Maxio:BaseUrl must be an absolute http(s) URL.", new[] { nameof(BaseUrl) });
        }
    }
}
