using System.Collections.Generic;
using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Nothing here has a default that names a site or catalog.
/// </summary>
public class MaxioSettings : IValidatableObject
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (secret: user-secrets / deployment configuration only).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult("Maxio:ApiKey is not configured.", new[] { nameof(ApiKey) });
        if (string.IsNullOrWhiteSpace(Subdomain))
            yield return new ValidationResult("Maxio:Subdomain is not configured.", new[] { nameof(Subdomain) });
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult("Maxio:ProductFamilyHandle is not configured.", new[] { nameof(ProductFamilyHandle) });
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            yield return new ValidationResult("Maxio:BaseUrl must be an absolute URL when set.", new[] { nameof(BaseUrl) });
    }
}
