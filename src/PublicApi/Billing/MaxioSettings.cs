using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values come from user-secrets (development)
/// or the environment / a secret store (other deployments) — never from a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic user name). Secret.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; the API host is derived from it.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maps the deployment's environment variables onto the <c>Maxio:</c> keys, as a fallback only:
    /// a key already supplied by any configuration source (user-secrets, appsettings, <c>Maxio__*</c>
    /// environment variables, command line) is left untouched.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string?>> EnvironmentFallbacks(
        Func<string, string?> currentValue, Func<string, string?> readEnvironment)
    {
        var map = new Dictionary<string, string>
        {
            [$"{SectionName}:{nameof(ApiKey)}"] = "MAXIO_API_KEY",
            [$"{SectionName}:{nameof(Subdomain)}"] = "MAXIO_SITE_SUBDOMAIN",
            [$"{SectionName}:{nameof(ProductFamilyHandle)}"] = "MAXIO_DEFAULT_PRODUCT_FAMILY",
        };
        foreach (var (key, variable) in map)
        {
            if (!string.IsNullOrWhiteSpace(currentValue(key)))
            {
                continue;
            }
            var value = readEnvironment(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                yield return new KeyValuePair<string, string?>(key, value);
            }
        }
    }
}

/// <summary>
/// Startup validation (registered with <c>ValidateOnStart</c>): PublicApi refuses to boot when a required
/// Maxio setting is missing or blank. Messages name the key and never echo a value.
/// </summary>
public partial class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubdomainPattern();

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the MAXIO_API_KEY environment variable, or your secret store.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured. Set it via user-secrets or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                failures.Add("Maxio:Subdomain is not configured (and no Maxio:BaseUrl override is set). Set it via user-secrets or the MAXIO_SITE_SUBDOMAIN environment variable.");
            }
            else if (!SubdomainPattern().IsMatch(options.Subdomain.Trim()))
            {
                failures.Add("Maxio:Subdomain must be a bare site subdomain (letters, digits and hyphens), not a URL.");
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                 || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            failures.Add("Maxio:BaseUrl must be an absolute https URL (http is accepted for loopback hosts only).");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
