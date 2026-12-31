using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Connection to a Maxio Advanced Billing site. The API key is a secret: keep it in user-secrets or the environment.
/// </summary>
public class MaxioOptions : IValidatableObject
{
    public const string CONFIG_NAME = "Maxio";

    [Required]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Subdomain of the site, used to derive the API address unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    [Required]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional API address that is used as is, e.g. for a site hosted in the EU or a test double.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Address to resolve relative resource paths against. The trailing slash keeps any path in the address intact.
    /// </summary>
    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();
        return new Uri(address.EndsWith('/') ? address : address + "/", UriKind.Absolute);
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                yield return new ValidationResult("BaseUrl must be an absolute http(s) address.", new[] { nameof(BaseUrl) });
            }
        }
        // The API key is sent to this host, so don't let a malformed value turn into a different one.
        else if (!Regex.IsMatch(Subdomain ?? string.Empty, "^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$"))
        {
            yield return new ValidationResult("Either BaseUrl or a valid Subdomain is required.", new[] { nameof(Subdomain) });
        }
    }
}
