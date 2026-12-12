using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. No value is hard-coded: in development they come from
/// .NET user-secrets, in a deployment from any configuration provider (e.g. environment variables <c>Maxio__ApiKey</c>).
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic user name). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain the base address is derived from. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the offered plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address instead of deriving one from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional Maxio data-centre: <c>US</c> (default) or <c>EU</c>. Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Environment { get; set; }

    /// <summary><c>Maxio:AttemptTimeout</c> — bound on one HTTP attempt to Maxio. Default 15 s.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary><c>Maxio:ReadBudget</c> — total time a read endpoint may spend on Maxio, retries included. Default 30 s.</summary>
    public TimeSpan ReadBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary><c>Maxio:WriteBudget</c> — total time the subscribe flow may spend on Maxio (finds, writes, re-finds). Default 60 s.</summary>
    public TimeSpan WriteBudget { get; set; } = TimeSpan.FromSeconds(60);

    internal bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Refuses to start the host when the Maxio settings are missing or malformed. Messages name the key, never the value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    // A DNS label: what a Maxio site subdomain is substituted into (https://{site}.chargify.com).
    private static readonly Regex SubdomainPattern = new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = Collect(options);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    public static List<string> Collect(MaxioSettings s)
    {
        var failures = new List<string>();
        const string hint = " Set it with user-secrets (development) or a configuration provider such as the environment variable 'Maxio__<Key>'.";

        if (string.IsNullOrWhiteSpace(s.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured." + hint);
        }

        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured." + hint);
        }

        if (s.HasBaseUrlOverride)
        {
            if (!Uri.TryCreate(s.BaseUrl!.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when it is set.");
            }
            else if (s.BaseUrl.Contains('{') || s.BaseUrl.Contains('}'))
            {
                failures.Add("Maxio:BaseUrl must be a literal URL (no '{placeholders}'); it is used verbatim.");
            }
        }
        else if (string.IsNullOrWhiteSpace(s.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set)." + hint);
        }
        else if (!SubdomainPattern.IsMatch(s.Subdomain.Trim()))
        {
            failures.Add("Maxio:Subdomain must be a bare site subdomain (letters, digits and hyphens), not a URL.");
        }

        if (!string.IsNullOrWhiteSpace(s.Environment) && MaxioBillingRegistration.ParseEnvironment(s.Environment) is null)
        {
            failures.Add("Maxio:Environment must be 'US' or 'EU' when it is set.");
        }

        if (s.AttemptTimeout <= TimeSpan.Zero || s.ReadBudget <= TimeSpan.Zero || s.WriteBudget <= TimeSpan.Zero)
        {
            failures.Add("Maxio:AttemptTimeout, Maxio:ReadBudget and Maxio:WriteBudget must be positive durations.");
        }

        return failures;
    }
}
