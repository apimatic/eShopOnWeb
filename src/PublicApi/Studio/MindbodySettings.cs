using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded; secrets come from user-secrets or the host configuration.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names every missing or blank key (never the values), or null when the settings are usable.</summary>
    public string? Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(SiteId)) problems.Add($"{SectionName}:SiteId is not configured");
        else if (!int.TryParse(SiteId, out _)) problems.Add($"{SectionName}:SiteId must be a number");
        if (string.IsNullOrWhiteSpace(Username)) problems.Add($"{SectionName}:Username is not configured");
        if (string.IsNullOrWhiteSpace(Password)) problems.Add($"{SectionName}:Password is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL when set");
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }
}

/// <summary>Makes the host refuse to start when a Mindbody key is missing or blank; the message names keys, never values.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var problem = options.Validate();
        return problem is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail("Mindbody integration is not configured: " + problem + ".");
    }
}
