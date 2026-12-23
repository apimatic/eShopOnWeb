using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the <c>Maxio</c> configuration
/// section. Supply them through user-secrets or environment variables (<c>Maxio__ApiKey</c>, ...);
/// none of them has a default that points at a real site.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    private const string UsEnvironment = "US";
    private const string EuEnvironment = "EU";

    // A site subdomain becomes a host name label, so anything else must be refused rather than
    // interpolated into a URL.
    private static readonly Regex _subdomainPattern =
        new("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>API key of the Maxio site. Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the Maxio site, e.g. <c>acme</c> for <c>acme.chargify.com</c>.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are sold as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. When set it is used verbatim as the API base address and <see cref="Subdomain"/> and
    /// <see cref="Environment"/> are ignored.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional. Where the site is hosted: <c>US</c> (default) or <c>EU</c>. Only used to derive the
    /// base address from <see cref="Subdomain"/>.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Describes what is missing or invalid, naming configuration keys only - never their values.
    /// Empty when the integration can be used.
    /// </summary>
    public IReadOnlyList<string> GetConfigurationProblems()
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            problems.Add($"{SectionName}:{nameof(ApiKey)} is not set.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            problems.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is not set.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!TryParseBaseUrl(BaseUrl, out _))
            {
                problems.Add($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} is not set (or set {SectionName}:{nameof(BaseUrl)} instead).");
        }
        else
        {
            if (!_subdomainPattern.IsMatch(Subdomain.Trim()))
            {
                problems.Add($"{SectionName}:{nameof(Subdomain)} is not a valid site subdomain.");
            }

            if (HostSuffixFor(Environment) is null)
            {
                problems.Add($"{SectionName}:{nameof(Environment)} must be '{UsEnvironment}' or '{EuEnvironment}'.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The address every API path is appended to. Call only when
    /// <see cref="GetConfigurationProblems"/> reports nothing.
    /// </summary>
    public Uri GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!TryParseBaseUrl(BaseUrl, out var baseUrl))
            {
                throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
            }

            return baseUrl;
        }

        var hostSuffix = HostSuffixFor(Environment);
        if (string.IsNullOrWhiteSpace(Subdomain) || !_subdomainPattern.IsMatch(Subdomain.Trim()) || hostSuffix is null)
        {
            throw new InvalidOperationException($"The {SectionName} configuration section does not identify a site.");
        }

        return new Uri($"https://{Subdomain.Trim()}.{hostSuffix}/");
    }

    // Hosts published by Maxio for Advanced Billing sites: {subdomain}.chargify.com (US) and
    // {subdomain}.ebilling.maxio.com (EU).
    private static string? HostSuffixFor(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment) || environment.Trim().Equals(UsEnvironment, StringComparison.OrdinalIgnoreCase))
        {
            return "chargify.com";
        }

        return environment.Trim().Equals(EuEnvironment, StringComparison.OrdinalIgnoreCase) ? "ebilling.maxio.com" : null;
    }

    private static bool TryParseBaseUrl(string value, out Uri baseUrl)
    {
        // The override is taken as given; the only adjustment is a trailing slash, without which
        // the last path segment of the override would be dropped when API paths are appended.
        var text = value.Trim();
        if (!text.EndsWith('/'))
        {
            text += "/";
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp)
            && string.IsNullOrEmpty(parsed.Query)
            && string.IsNullOrEmpty(parsed.Fragment))
        {
            baseUrl = parsed;
            return true;
        }

        baseUrl = null!;
        return false;
    }
}
