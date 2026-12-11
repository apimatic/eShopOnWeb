using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret — user-secrets / deployment config only).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public System.Collections.Generic.IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult($"{SectionName}:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            yield return new ValidationResult($"{SectionName}:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult($"{SectionName}:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            yield return new ValidationResult($"{SectionName}:BaseUrl must be an absolute http(s) URL when set.");
    }
}
