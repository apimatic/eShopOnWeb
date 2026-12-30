using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio:</c> configuration section.
/// Values come from configuration only (user-secrets in Development, environment variables such as
/// <c>Maxio__ApiKey</c> or a secret store elsewhere) and are never committed to the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c>: the Maxio API key, sent as the HTTP Basic username.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c>: the Maxio site subdomain, used to build the API host.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c>: the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c>: optional. When set, it is used verbatim as the API base address instead of the
    /// address derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Refuses to start the host when the Maxio settings cannot work. Runs on start, not on first request.
/// Messages name the missing key and never echo a value.
/// </summary>
public sealed partial class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$")]
    private static partial Regex SubdomainPattern();

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{MaxioSettings.SectionName}:ApiKey is not configured. Set it via user-secrets, an environment variable or your secret store.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"{MaxioSettings.SectionName}:ProductFamilyHandle is not configured.");
        }

        if (options.HasBaseUrlOverride)
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{MaxioSettings.SectionName}:BaseUrl must be an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add($"{MaxioSettings.SectionName}:Subdomain is not configured (required unless {MaxioSettings.SectionName}:BaseUrl is set).");
        }
        else if (!SubdomainPattern().IsMatch(options.Subdomain))
        {
            failures.Add($"{MaxioSettings.SectionName}:Subdomain must be a single DNS label (the site subdomain only, not a URL).");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
