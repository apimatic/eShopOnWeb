using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>The <c>Maxio</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The Maxio site: <c>https://{Subdomain}.chargify.com</c>. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The product family whose products are the plans this shop offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address as it is, instead of deriving one from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Stops the host from starting on incomplete settings. Messages name keys, never values.</summary>
public partial class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add(Missing(nameof(MaxioSettings.ApiKey)));
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add(Missing(nameof(MaxioSettings.ProductFamilyHandle)));
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} must be an absolute http or https URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add(Missing(nameof(MaxioSettings.Subdomain)));
        }
        else if (!SubdomainPattern().IsMatch(options.Subdomain))
        {
            failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Subdomain)} must be the bare site name, without scheme or domain.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Missing(string key) =>
        $"{MaxioSettings.SectionName}:{key} is not configured. Set it through user-secrets, an environment variable or your secret store.";

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$")]
    private static partial Regex SubdomainPattern();
}
