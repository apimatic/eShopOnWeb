using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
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

/// <summary>Refuses to start the host when a Mindbody setting is missing or blank.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        const string SectionName = MindbodySettings.SectionName;
        var errors = new System.Collections.Generic.List<string>();
        void Require(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                errors.Add($"{SectionName}:{key} is not configured.");
        }
        Require(nameof(MindbodySettings.ApiKey), options.ApiKey);
        Require(nameof(MindbodySettings.SiteId), options.SiteId);
        Require(nameof(MindbodySettings.Username), options.Username);
        Require(nameof(MindbodySettings.Password), options.Password);
        if (!string.IsNullOrWhiteSpace(options.SiteId) && !int.TryParse(options.SiteId, out _))
            errors.Add($"{SectionName}:SiteId must be a number.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            errors.Add($"{SectionName}:BaseUrl must be an absolute URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
