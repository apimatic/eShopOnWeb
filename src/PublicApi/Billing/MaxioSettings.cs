using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio:</c> configuration section.
/// Values come from user-secrets (development) or the MAXIO_* environment variables
/// (see <see cref="MaxioConfigurationExtensions"/>); none are hard-coded or committed.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (HTTP Basic username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; derives <c>https://{subdomain}.chargify.com</c>. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: when set, used verbatim as the API base address instead of deriving one from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>
/// Startup validation for <see cref="MaxioSettings"/>: the host refuses to start when a required value is missing
/// or blank. Messages name the configuration key, never the value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{MaxioSettings.SectionName}:ApiKey is not configured (set it with user-secrets or the MAXIO_API_KEY environment variable).");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"{MaxioSettings.SectionName}:ProductFamilyHandle is not configured (set it with user-secrets or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable).");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                failures.Add($"{MaxioSettings.SectionName}:Subdomain is not configured (set it with user-secrets or the MAXIO_SITE_SUBDOMAIN environment variable), and no {MaxioSettings.SectionName}:BaseUrl override is set.");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri)
                 || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add($"{MaxioSettings.SectionName}:BaseUrl must be an absolute http(s) URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
