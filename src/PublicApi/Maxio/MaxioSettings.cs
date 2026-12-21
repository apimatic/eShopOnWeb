using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Fail-fast validation: the host refuses to start with a missing key. Values are never echoed.</summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) failures.Add($"{MaxioSettings.SectionName}:ApiKey is not configured (set it via user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(o.Subdomain) && string.IsNullOrWhiteSpace(o.BaseUrl))
            failures.Add($"{MaxioSettings.SectionName}:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) failures.Add($"{MaxioSettings.SectionName}:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            failures.Add($"{MaxioSettings.SectionName}:BaseUrl must be an absolute http(s) URL.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
