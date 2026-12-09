using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    [Required(AllowEmptyStrings = false)] public string? ApiKey { get; set; }
    [Required(AllowEmptyStrings = false)] public string? SiteId { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Username { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s, out string? failure)
    {
        failure = null;
        if (string.IsNullOrWhiteSpace(s.ApiKey)) failure = "Mindbody:ApiKey is not configured";
        else if (string.IsNullOrWhiteSpace(s.SiteId)) failure = "Mindbody:SiteId is not configured";
        else if (string.IsNullOrWhiteSpace(s.Username)) failure = "Mindbody:Username is not configured";
        else if (string.IsNullOrWhiteSpace(s.Password)) failure = "Mindbody:Password is not configured";
        else if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            failure = "Mindbody:BaseUrl is not an absolute URL";
        return failure is null;
    }
}

/// <summary>Refuses to start the host when a Mindbody setting is missing or blank (names the key, never the value).</summary>
public class MindbodySettingsValidator : Microsoft.Extensions.Options.IValidateOptions<MindbodySettings>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, MindbodySettings options) =>
        MindbodySettings.IsValid(options, out var failure)
            ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
            : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(failure!);
}
