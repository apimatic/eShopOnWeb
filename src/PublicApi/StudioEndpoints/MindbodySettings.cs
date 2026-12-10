using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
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

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a Mindbody setting is missing or blank.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var failures = new List<string>();
        void Require(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                failures.Add($"{MindbodySettings.SectionName}:{key} is not configured.");
        }
        Require(nameof(MindbodySettings.ApiKey), options.ApiKey);
        Require(nameof(MindbodySettings.SiteId), options.SiteId);
        Require(nameof(MindbodySettings.Username), options.Username);
        Require(nameof(MindbodySettings.Password), options.Password);

        if (!string.IsNullOrWhiteSpace(options.SiteId) && !int.TryParse(options.SiteId, out _))
            failures.Add($"{MindbodySettings.SectionName}:{nameof(MindbodySettings.SiteId)} must be a number.");

        if (options.BaseUrl is not null && options.BaseUrl.Length > 0 &&
            !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            failures.Add($"{MindbodySettings.SectionName}:{nameof(MindbodySettings.BaseUrl)} must be an absolute http(s) URL.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
