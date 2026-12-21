using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;

/// <summary>
/// Fails with an actionable message when Maxio configuration is missing or malformed.
/// Validation runs when the typed client is first resolved (no secrets are logged).
/// </summary>
internal sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    private static readonly Regex SubdomainPattern = new("^[A-Za-z0-9][A-Za-z0-9-]*$", RegexOptions.Compiled);

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        if (options is null)
        {
            return ValidateOptionsResult.Fail("The Maxio configuration section is missing.");
        }

        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey must be provided.");
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain must be provided.");
        }
        else if (!SubdomainPattern.IsMatch(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain must be a single DNS label.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle must be provided.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            var validUri = Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                && (uri!.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

            if (!validUri)
            {
                failures.Add("Maxio:BaseUrl must be an absolute HTTP(S) URL when supplied.");
            }
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
