using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A validated, immutable snapshot of <see cref="MaxioOptions"/>.
/// </summary>
public sealed partial class MaxioSettings
{
    /// <summary>
    /// Server URL template from the <c>servers</c> block of the Maxio OpenAPI specification
    /// (<c>https://{site}.chargify.com</c>). Sites hosted elsewhere (for example the EU environment,
    /// <c>https://{site}.ebilling.maxio.com</c>) are addressed through <see cref="MaxioOptions.BaseUrl"/>.
    /// </summary>
    private const string ServerUrlTemplate = "https://{0}.chargify.com/";

    private MaxioSettings(Uri baseAddress, string apiKey, string productFamilyHandle)
    {
        BaseAddress = baseAddress;
        ApiKey = apiKey;
        ProductFamilyHandle = productFamilyHandle;
    }

    /// <summary>API base address; always ends in <c>/</c> so operation paths resolve beneath it.</summary>
    public Uri BaseAddress { get; }

    public string ApiKey { get; }

    public string ProductFamilyHandle { get; }

    /// <summary>
    /// Validates the options. Returns <c>false</c> with human-readable problems (which name settings, never their
    /// values) when the integration cannot run.
    /// </summary>
    public static bool TryCreate(MaxioOptions options, out MaxioSettings? settings, out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        Uri? baseAddress = null;

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            found.Add($"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ApiKey)} is not set.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            found.Add($"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} is not set.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            // The override is taken as given; the only adjustment is a trailing slash on the path so that
            // "https://host/prefix" and "https://host/prefix/" both resolve operations beneath the prefix.
            var candidate = options.BaseUrl.Trim();
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp)
                || !string.IsNullOrEmpty(parsed.Query)
                || !string.IsNullOrEmpty(parsed.Fragment))
            {
                found.Add($"{MaxioOptions.SectionName}:{nameof(MaxioOptions.BaseUrl)} must be an absolute http(s) URL without query or fragment.");
            }
            else
            {
                baseAddress = candidate.EndsWith('/') ? parsed : new Uri(candidate + "/", UriKind.Absolute);
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            found.Add($"Either {MaxioOptions.SectionName}:{nameof(MaxioOptions.Subdomain)} or {MaxioOptions.SectionName}:{nameof(MaxioOptions.BaseUrl)} must be set.");
        }
        else
        {
            var subdomain = options.Subdomain.Trim();
            if (!SubdomainPattern().IsMatch(subdomain))
            {
                // Guards the host we send the API key to: a subdomain is a single DNS label, nothing else.
                found.Add($"{MaxioOptions.SectionName}:{nameof(MaxioOptions.Subdomain)} must be a single DNS label (letters, digits and hyphens).");
            }
            else
            {
                baseAddress = new Uri(string.Format(System.Globalization.CultureInfo.InvariantCulture, ServerUrlTemplate, subdomain), UriKind.Absolute);
            }
        }

        problems = found;
        if (found.Count > 0 || baseAddress is null)
        {
            settings = null;
            return false;
        }

        settings = new MaxioSettings(baseAddress, options.ApiKey!.Trim(), options.ProductFamilyHandle!.Trim());
        return true;
    }

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SubdomainPattern();
}
