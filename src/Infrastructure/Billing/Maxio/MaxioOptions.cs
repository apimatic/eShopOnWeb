using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the <c>Maxio</c> configuration
/// section. Nothing here has a site-specific default: the same build runs against any Maxio site.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public const string DefaultPaymentCollectionMethod = "remittance";

    // Hosts documented by Maxio for the two hosting regions (see the official SDK's Environment enum).
    private const string UsHostSuffix = "chargify.com";
    private const string EuHostSuffix = "ebilling.maxio.com";

    private static readonly Regex _dnsLabel = new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>API key; sent as the Basic-auth user name. Secret — never log or commit it.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain, used to derive the API base address when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional hosting region used when deriving the base address from the subdomain:
    /// <c>US</c> (default) or <c>EU</c>. Ignored when <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Optional. Collection method requested for new subscriptions. Defaults to <c>remittance</c>
    /// (invoice billing), the Maxio method that does not need a payment profile — eShopOnWeb does
    /// not capture cards for subscriptions. Set to an empty string to send none and inherit the
    /// site default.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = DefaultPaymentCollectionMethod;

    /// <summary>Optional. How long the plan catalog is cached, in seconds; 0 disables caching.</summary>
    public int PlanCacheSeconds { get; set; } = 60;

    /// <summary>Returns the problems that prevent calling Maxio; empty when the settings are usable.</summary>
    public IReadOnlyList<string> Validate()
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
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                problems.Add($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            problems.Add($"Either {SectionName}:{nameof(Subdomain)} or {SectionName}:{nameof(BaseUrl)} must be set.");
        }
        else
        {
            if (!_dnsLabel.IsMatch(Subdomain.Trim()))
            {
                problems.Add($"{SectionName}:{nameof(Subdomain)} is not a valid site subdomain.");
            }

            if (ResolveHostSuffix() is null)
            {
                problems.Add($"{SectionName}:{nameof(Environment)} must be 'US' or 'EU'.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The API base address, always ending in '/': <see cref="BaseUrl"/> verbatim when set,
    /// otherwise derived from <see cref="Subdomain"/>. Call only after <see cref="Validate"/> passes.
    /// </summary>
    public string ResolveBaseAddress()
    {
        var address = !string.IsNullOrWhiteSpace(BaseUrl)
            ? BaseUrl.Trim()
            : $"https://{Subdomain!.Trim()}.{ResolveHostSuffix()}";

        return address.EndsWith('/') ? address : address + "/";
    }

    private string? ResolveHostSuffix()
    {
        var environment = Environment?.Trim();
        if (string.IsNullOrEmpty(environment) || environment.Equals("US", StringComparison.OrdinalIgnoreCase))
        {
            return UsHostSuffix;
        }

        return environment.Equals("EU", StringComparison.OrdinalIgnoreCase) ? EuHostSuffix : null;
    }
}
