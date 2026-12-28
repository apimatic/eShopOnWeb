using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            errors.Add("Maxio:ApiKey is not configured (set it via user-secrets or the Maxio__ApiKey environment variable).");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle))
            errors.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!o.HasBaseUrl && string.IsNullOrWhiteSpace(o.Subdomain))
            errors.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        if (o.HasBaseUrl && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            errors.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
