using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Bound from the "Maxio" configuration section (user-secrets in dev, env vars Maxio__ApiKey etc. elsewhere).</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        // Messages name keys only, never values.
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) errors.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) errors.Add("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(o.Subdomain))
                errors.Add("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        }
        else if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
        {
            errors.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
