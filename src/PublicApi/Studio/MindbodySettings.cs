using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the "Mindbody:" configuration section. No values are hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Host refuses to start when any credential part is missing or blank.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add("Mindbody:Password");
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings are not configured: " + string.Join(", ", missing)
                + ". Set them via user-secrets, environment variables (Mindbody__<Key>) or your secret store.");
    }
}
