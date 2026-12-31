using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Connection settings for Maxio Advanced Billing. <see cref="ApiKey"/> is a secret: supply it through user-secrets,
/// environment variables or a key vault, never through a file in the repository.
/// </summary>
public class MaxioSettings : IValidatableObject
{
    public const string CONFIG_NAME = "Maxio";

    [Required]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The site's subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    [Required]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional. Used as the API base address instead of the one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API base address, with the trailing slash that relative request URIs need in order to resolve below it.</summary>
    public Uri GetBaseAddress() =>
        new(string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com/" : BaseUrl.TrimEnd('/') + "/");

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                yield return new ValidationResult($"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
            }
        }
        else if (!Regex.IsMatch(Subdomain ?? string.Empty, "^[A-Za-z0-9-]+$"))
        {
            yield return new ValidationResult(
                $"{CONFIG_NAME}:{nameof(Subdomain)} must be a valid subdomain when {CONFIG_NAME}:{nameof(BaseUrl)} is not set.");
        }
    }
}
