using System.Collections.Generic;
using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the "Maxio:" configuration section. Nothing here has a default that points at a real site.
/// </summary>
public class MaxioOptions : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret; user-secrets / deployment configuration only).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address; when set it is used verbatim instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult("Maxio:ApiKey is not configured (set it with user-secrets or deployment configuration).");
        if (string.IsNullOrWhiteSpace(Subdomain))
            yield return new ValidationResult("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            yield return new ValidationResult("Maxio:BaseUrl is set but is not an absolute http(s) URL.");
    }
}
