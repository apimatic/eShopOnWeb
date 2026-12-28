using System.Collections.Generic;
using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio:" configuration section. Values come from user-secrets / environment, never from the repo.
/// </summary>
public class MaxioSettings : IValidatableObject
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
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
                yield return new ValidationResult("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).", new[] { nameof(Subdomain) });
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            yield return new ValidationResult("Maxio:BaseUrl must be an absolute http(s) URL.", new[] { nameof(BaseUrl) });
        }
    }
}
