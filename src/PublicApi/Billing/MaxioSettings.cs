using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio:</c> configuration section.
/// Values come from user-secrets (development) or the deployment's configuration/environment;
/// none of them is ever committed to the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (HTTP Basic username; the password is the literal <c>x</c>).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain, e.g. the sandbox site.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address
    /// instead of one derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Startup validation for <see cref="MaxioSettings"/> (registered with <c>ValidateOnStart</c>), so a
/// missing or blank setting stops the host from starting instead of failing the first shopper's request.
/// Messages name the configuration key and never echo a value.
/// </summary>
public sealed partial class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]*$")]
    private static partial Regex SubdomainPattern();

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets or the deployment's configuration (environment variable MAXIO_API_KEY or Maxio__ApiKey).");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured. Set it via user-secrets or the deployment's configuration (MAXIO_DEFAULT_PRODUCT_FAMILY or Maxio__ProductFamilyHandle).");
        }

        if (options.HasBaseUrlOverride)
        {
            if (!Uri.TryCreate(options.BaseUrl!.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add("Maxio:BaseUrl is set but is not an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (and no Maxio:BaseUrl override is set). Set it via user-secrets or the deployment's configuration (MAXIO_SITE_SUBDOMAIN or Maxio__Subdomain).");
        }
        else if (!SubdomainPattern().IsMatch(options.Subdomain.Trim()))
        {
            failures.Add("Maxio:Subdomain must be the bare site subdomain (letters, digits and hyphens only), not a host name or URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
