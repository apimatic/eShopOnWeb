using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. No value is hard-coded anywhere.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (user-secrets / environment; never in a repo file).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; the API base address is derived from it unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this app offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            errors.Add("Maxio:ApiKey is not configured (set it with user-secrets or the host's configuration).");
        if (string.IsNullOrWhiteSpace(options.Subdomain))
            errors.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            errors.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) &&
            !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            errors.Add("Maxio:BaseUrl is set but is not an absolute http(s) URL.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
