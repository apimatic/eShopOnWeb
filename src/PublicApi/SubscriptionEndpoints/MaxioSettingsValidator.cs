using System;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Fails fast with actionable messages when Maxio settings are incomplete.</summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    private static readonly Regex SubdomainPattern =
        new("^[A-Za-z0-9][A-Za-z0-9-]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        if (options is null)
        {
            return ValidateOptionsResult.Fail("Maxio settings are missing.");
        }

        var errors = new System.Collections.Generic.List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            errors.Add("Maxio:ApiKey is required (MAXIO_API_KEY).");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            errors.Add("Maxio:ProductFamilyHandle is required (MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                errors.Add("Maxio:Subdomain is required unless Maxio:BaseUrl is set (MAXIO_SITE_SUBDOMAIN).");
            }
            else if (!SubdomainPattern.IsMatch(options.Subdomain.Trim()))
            {
                errors.Add("Maxio:Subdomain may contain only letters, digits and hyphens.");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            errors.Add("Maxio:BaseUrl must be an absolute http/https URL.");
        }

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }
}
