using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set it is used verbatim as the Mindbody API base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Fails host start-up when a Mindbody setting is missing or blank.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(options.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(options.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(options.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            return ValidateOptionsResult.Fail("Mindbody settings are not configured: " + string.Join(", ", missing) +
                                              ". Set them with user-secrets or environment variables.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) &&
            !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            return ValidateOptionsResult.Fail("Mindbody:BaseUrl must be an absolute URL when set.");
        return ValidateOptionsResult.Success;
    }
}
