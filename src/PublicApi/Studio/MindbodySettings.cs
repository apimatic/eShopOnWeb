using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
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

/// <summary>Refuses to start the host when a required Mindbody setting is missing or blank.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var failures = new System.Collections.Generic.List<string>();
        void Require(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                failures.Add($"{MindbodySettings.SectionName}:{key} is not configured. Set it with user-secrets or your secret store.");
        }
        Require(nameof(MindbodySettings.ApiKey), options.ApiKey);
        Require(nameof(MindbodySettings.SiteId), options.SiteId);
        Require(nameof(MindbodySettings.Username), options.Username);
        Require(nameof(MindbodySettings.Password), options.Password);

        if (!string.IsNullOrWhiteSpace(options.BaseUrl)
            && !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            failures.Add($"{MindbodySettings.SectionName}:BaseUrl must be an absolute http(s) URL when set.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
