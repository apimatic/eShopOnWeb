using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) missing.Add("Maxio:ApiKey is not configured (set it via user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(options.Subdomain)) missing.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle)) missing.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            missing.Add("Maxio:BaseUrl is set but is not an absolute URI.");
        return missing.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(missing);
    }
}
