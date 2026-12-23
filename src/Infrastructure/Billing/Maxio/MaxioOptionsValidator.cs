using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Validates <see cref="MaxioOptions"/>. Failure messages name configuration keys only -
/// never values - so they are safe to log and to return to API callers.
/// </summary>
public sealed class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    // A subdomain is a single DNS label; anything else could redirect requests (and the
    // API key) to another host once substituted into the server URL.
    private static readonly Regex _dnsLabel = new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add(Missing(nameof(MaxioOptions.ApiKey)));
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add(Missing(nameof(MaxioOptions.ProductFamilyHandle)));
        }

        if (options.HasBaseUrlOverride)
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{Key(nameof(MaxioOptions.BaseUrl))} must be an absolute http(s) URL.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                failures.Add($"{Key(nameof(MaxioOptions.Subdomain))} is required when {Key(nameof(MaxioOptions.BaseUrl))} is not set.");
            }
            else if (!_dnsLabel.IsMatch(options.Subdomain))
            {
                failures.Add($"{Key(nameof(MaxioOptions.Subdomain))} must be the bare site subdomain (letters, digits and hyphens).");
            }

            if (!MaxioOptions.IsKnownEnvironment(options.EffectiveEnvironment))
            {
                failures.Add($"{Key(nameof(MaxioOptions.Environment))} must be one of: {string.Join(", ", MaxioOptions.KnownEnvironments)}.");
            }
        }

        if (!MaxioOptions.CollectionMethods.Contains(options.PaymentCollectionMethod ?? string.Empty))
        {
            failures.Add($"{Key(nameof(MaxioOptions.PaymentCollectionMethod))} must be one of: {string.Join(", ", MaxioOptions.CollectionMethods)}.");
        }

        if (options.TimeoutSeconds is < 1 or > 300)
        {
            failures.Add($"{Key(nameof(MaxioOptions.TimeoutSeconds))} must be between 1 and 300.");
        }

        if (options.MaxRetries is < 0 or > 5)
        {
            failures.Add($"{Key(nameof(MaxioOptions.MaxRetries))} must be between 0 and 5.");
        }

        if (options.PlanCacheSeconds < 0)
        {
            failures.Add($"{Key(nameof(MaxioOptions.PlanCacheSeconds))} must not be negative.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Key(string property) => $"{MaxioOptions.SectionName}:{property}";

    private static string Missing(string property) => $"{Key(property)} is required.";
}
