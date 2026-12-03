using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a credential is missing or blank.</summary>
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
                ". Set them with user-secrets or environment variables (Mindbody__ApiKey, ...).");
        if (!int.TryParse(options.SiteId, out _))
            return ValidateOptionsResult.Fail("Mindbody:SiteId must be an integer.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) &&
            !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            return ValidateOptionsResult.Fail("Mindbody:BaseUrl must be an absolute http(s) URL when set.");
        return ValidateOptionsResult.Success;
    }
}
