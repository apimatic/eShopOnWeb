using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio</c> configuration section. No value has a
/// default: which site and which catalog a deployment talks to is entirely configuration.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> - the site's API key (a secret; user-secrets or the deployment's secret store).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> - the site subdomain the API address is derived from.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> - the product family whose products are the plans on offer.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> - optional. When set it is used verbatim as the API base address and
    /// <see cref="Subdomain"/> is not consulted.
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Run at host start (ValidateOnStart), so a missing or blank setting stops the application from
/// booting instead of surfacing on the first shopper's request. Messages name the key and never a value.
/// </summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add(Missing(nameof(MaxioSettings.ApiKey)));
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add(Missing(nameof(MaxioSettings.ProductFamilyHandle)));
        }

        if (options.HasBaseUrl)
        {
            var baseUrl = options.BaseUrl!;
            var isLiteralHttpUrl = Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && baseUrl.IndexOfAny(new[] { '{', '}' }) < 0;
            if (!isLiteralHttpUrl)
            {
                failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} is set but is not an absolute http(s) URL. " +
                             "It is used verbatim as the API base address, so it cannot contain placeholders.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Subdomain)} is not configured " +
                         $"(and {MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} is not set to override it). " +
                         "Set it via user-secrets, an environment variable or your secret store before starting the app.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }

    private static string Missing(string key) =>
        $"{MaxioSettings.SectionName}:{key} is not configured. " +
        "Set it via user-secrets, an environment variable or your secret store before starting the app.";
}
