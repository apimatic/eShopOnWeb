using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Settings for the Maxio Advanced Billing site, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The site's subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>API handle of the product family whose products are offered as plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional API base address, used as is instead of the one derived from <see cref="Subdomain"/>.
    /// Needed for sites that are not on the default US host.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();

        // Without the trailing slash, HttpClient would drop the last path segment when combining URIs.
        return new Uri(baseUrl.TrimEnd('/') + "/");
    }
}

/// <remarks>Messages name the offending key but never its value.</remarks>
public class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    private static readonly Regex _dnsLabel = new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{MaxioOptions.CONFIG_NAME}:{nameof(MaxioOptions.ApiKey)} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"{MaxioOptions.CONFIG_NAME}:{nameof(MaxioOptions.ProductFamilyHandle)} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!_dnsLabel.IsMatch(options.Subdomain ?? string.Empty))
            {
                failures.Add($"{MaxioOptions.CONFIG_NAME}:{nameof(MaxioOptions.Subdomain)} must be a valid subdomain " +
                    $"unless {MaxioOptions.CONFIG_NAME}:{nameof(MaxioOptions.BaseUrl)} is set.");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add($"{MaxioOptions.CONFIG_NAME}:{nameof(MaxioOptions.BaseUrl)} must be an absolute http(s) URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
