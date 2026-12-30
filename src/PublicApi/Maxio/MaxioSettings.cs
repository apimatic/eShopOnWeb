using System;
using System.Collections.Generic;
using System.Linq;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section
/// (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl).
/// </summary>
public class MaxioSettings
{
    public const string SECTION_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        string.Equals(Environment?.Trim(), "Eu", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;
}

/// <summary>Refuses to start the host when a Maxio setting is missing or malformed.</summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured. Set it through user-secrets or your secret store.");
        }
        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured.");
        }
        if (string.IsNullOrWhiteSpace(options.Environment))
        {
            failures.Add("Maxio:Environment is not configured (expected 'US' or 'EU').");
        }
        else if (!new[] { "us", "eu" }.Contains(options.Environment.Trim().ToLowerInvariant()))
        {
            failures.Add("Maxio:Environment must be 'US' or 'EU'.");
        }
        if (!string.IsNullOrWhiteSpace(options.BaseUrl)
            && !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                 && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
        {
            failures.Add("Maxio:BaseUrl, when set, must be an absolute http(s) URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
