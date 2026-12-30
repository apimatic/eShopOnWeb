using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. No value is hard-coded anywhere;
/// ApiKey comes from user-secrets / environment (Maxio__ApiKey), never from a repo file.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one Maxio HTTP attempt.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;
    /// <summary>Total budget for one endpoint call, including find/write/find and retries.</summary>
    public int CallBudgetSeconds { get; set; } = 30;
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Maxio:ApiKey is not configured (set it with user-secrets or the Maxio__ApiKey environment variable)");
        if (string.IsNullOrWhiteSpace(o.Subdomain)) missing.Add("Maxio:Subdomain is not configured");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) missing.Add("Maxio:ProductFamilyHandle is not configured");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            missing.Add("Maxio:BaseUrl, when set, must be an absolute http(s) URL");
        if (o.AttemptTimeoutSeconds <= 0 || o.CallBudgetSeconds <= 0) missing.Add("Maxio timeouts must be positive");
        return missing.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(missing);
    }
}
