using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>API key of the Maxio site. A secret: supply it through user secrets, the environment or a vault.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The site, i.e. the first label of <c>https://{subdomain}.chargify.com</c>.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Used as is instead of the address derived from <see cref="Subdomain"/>, for example for a site
    /// hosted in the EU (<c>https://{subdomain}.ebilling.maxio.com</c>) or a test double.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();

        // Without the trailing slash, a path in the base address would be dropped when resolving relative URIs.
        return new Uri(address.EndsWith('/') ? address : address + "/", UriKind.Absolute);
    }
}

/// <summary>
/// Reports what is missing by key name only; the messages end up in logs, so they never contain the values.
/// </summary>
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

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
            }
        }
        else if (!SubdomainPattern().IsMatch(options.Subdomain ?? string.Empty))
        {
            // The subdomain decides which host receives the API key, so do not accept anything but a DNS label.
            failures.Add("Maxio:Subdomain must be a valid site subdomain when Maxio:BaseUrl is not set.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z")]
    private static partial Regex SubdomainPattern();
}
