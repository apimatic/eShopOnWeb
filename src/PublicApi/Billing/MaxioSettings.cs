using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is defaulted or hard-coded: the same
/// build runs against any Maxio site and catalog.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic user name). Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain the API base address is derived from.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set, used verbatim as the API base address instead of deriving one from
    /// <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// <c>Maxio:Environment</c> — optional hosting region of the site: <c>EU</c> selects the EU host; anything else
    /// (including unset) selects the US host. Only consulted when the base address is derived from the subdomain.
    /// </summary>
    public string? Environment { get; set; }

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Startup validation: the host refuses to start when a required setting is missing. Messages name the
/// configuration key, never its value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured (user-secrets in Development, or the MAXIO_API_KEY environment variable).");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured (or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable).");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                failures.Add("Maxio:Subdomain is not configured (or the MAXIO_SITE_SUBDOMAIN environment variable); it is required unless Maxio:BaseUrl is set.");
            }
            else if (Uri.CheckHostName(options.Subdomain.Trim()) == UriHostNameType.Unknown || options.Subdomain.Contains('.'))
            {
                failures.Add("Maxio:Subdomain must be a bare site subdomain (no scheme, dots or path).");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            failures.Add("Maxio:BaseUrl must be an absolute https URL when set.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
