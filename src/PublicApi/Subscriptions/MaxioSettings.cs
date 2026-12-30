using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section. No defaults: every value is deployment-supplied.</summary>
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
        // Messages name the key only; never the value.
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            return ValidateOptionsResult.Fail("Maxio:ApiKey is not configured (set it via user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle))
            return ValidateOptionsResult.Fail("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(o.Subdomain))
                return ValidateOptionsResult.Fail("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
        }
        else if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return ValidateOptionsResult.Fail("Maxio:BaseUrl is not a valid absolute URL.");
        }
        return ValidateOptionsResult.Success;
    }
}
