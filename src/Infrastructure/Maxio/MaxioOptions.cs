using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The Maxio site; the API is served from https://{Subdomain}.chargify.com.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>API handle of the product family whose products are offered as plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional. Used verbatim as the API base address instead of the one derived from <see cref="Subdomain"/>,
    /// e.g. for an EU-hosted site.
    /// </summary>
    public string? BaseUrl { get; set; }

    public string GetBaseAddress() =>
        string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
}

public partial class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is required.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            // The subdomain becomes part of the host the API key is sent to, so accept only a single DNS label.
            if (!DnsLabel().IsMatch(options.Subdomain ?? string.Empty))
            {
                failures.Add("Maxio:Subdomain must be a valid site subdomain when Maxio:BaseUrl is not set.");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?\z")]
    private static partial Regex DnsLabel();
}
