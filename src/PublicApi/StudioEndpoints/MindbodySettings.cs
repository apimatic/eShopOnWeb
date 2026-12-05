using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Bound from the "Mindbody:" configuration section. No value is ever hard-coded or committed.
/// </summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    [Required(AllowEmptyStrings = false)] public string? ApiKey { get; set; }
    [Required(AllowEmptyStrings = false)] public string? SiteId { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Username { get; set; }
    [Required(AllowEmptyStrings = false)] public string? Password { get; set; }

    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Fails the host at startup when a Mindbody setting is missing or blank.</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add("Mindbody:Password");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            missing.Add("Mindbody:BaseUrl (must be an absolute URL when set)");
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings are not configured: " + string.Join(", ", missing));
    }
}
