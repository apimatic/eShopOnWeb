using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Values are supplied through the <c>Maxio</c> configuration section (user-secrets locally,
/// environment variables in a deployed environment); no values are stored in this repository.
/// </summary>
public sealed class MaxioOptions : IValidatableObject
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Needed only when <see cref="BaseUrl"/> does not fully override the address.</summary>
    public string Subdomain { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim override for the API base address. When set, no URL is derived from
    /// <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The <c>servers</c> block of the Maxio OpenAPI specification declares a single server:
    /// <c>https://{site}.chargify.com</c> with a <c>site</c> variable. Sandbox sites use the
    /// same template with the sandbox site's subdomain.
    /// </summary>
    public string GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            {
                throw new OptionsValidationException(nameof(MaxioOptions), typeof(MaxioOptions),
                    new[] { "Maxio:BaseUrl must be an absolute URL when supplied." });
            }

            return BaseUrl;
        }

        return $"https://{Subdomain}.chargify.com/";
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            yield return new ValidationResult("Maxio:Subdomain is required when Maxio:BaseUrl is not set.",
                new[] { nameof(Subdomain) });
        }
        else if (!Regex.IsMatch(Subdomain, "^[A-Za-z0-9][A-Za-z0-9-]*$"))
        {
            yield return new ValidationResult("Maxio:Subdomain must be a DNS label.",
                new[] { nameof(Subdomain) });
        }
    }
}
