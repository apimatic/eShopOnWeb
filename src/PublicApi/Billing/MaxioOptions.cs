using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio</c> configuration section. No value has a default in
/// code: each deployment supplies its own site and catalog (user-secrets in development, environment otherwise).
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site's API key (from <c>MAXIO_API_KEY</c>). Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain (from <c>MAXIO_SITE_SUBDOMAIN</c>).</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose plans are offered (from <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c>).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set, it is used verbatim as the API base address and
    /// <see cref="Subdomain"/> is not used to derive one.
    /// </summary>
    public string? BaseUrl { get; set; }

    internal bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Refuses to start the host when the Maxio settings are missing or malformed, instead of failing on the first
/// billing call. Messages name the setting, never its value.
/// </summary>
public sealed partial class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it with 'dotnet user-secrets set Maxio:ApiKey <key>' " +
                         "or the MAXIO_API_KEY environment variable.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured. Set it with user-secrets or the " +
                         "MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        if (options.HasBaseUrl)
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            {
                failures.Add("Maxio:BaseUrl must be an absolute https URL (plain http is accepted for loopback hosts only).");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set). Set it with user-secrets " +
                         "or the MAXIO_SITE_SUBDOMAIN environment variable.");
        }
        else if (!SubdomainPattern().IsMatch(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain must be a bare site subdomain (letters, digits and hyphens), not a URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$")]
    private static partial Regex SubdomainPattern();
}
