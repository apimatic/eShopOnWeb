using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. Values come from configuration only.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set (no trailing slash).</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when any required Mindbody setting is missing or blank.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(options.SiteId)) missing.Add("Mindbody:SiteId");
        else if (!int.TryParse(options.SiteId, out _)) missing.Add("Mindbody:SiteId (must be an integer)");
        if (string.IsNullOrWhiteSpace(options.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(options.Password)) missing.Add("Mindbody:Password");
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets, environment variables or your secret store.");
    }
}
