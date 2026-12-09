using System;
using System.Collections.Generic;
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
    /// <summary>Optional override of the API base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    public int SiteIdNumber => int.Parse(SiteId!);
}

public sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) errors.Add("Mindbody:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.SiteId)) errors.Add("Mindbody:SiteId is not configured.");
        else if (!int.TryParse(o.SiteId, out _)) errors.Add("Mindbody:SiteId must be an integer.");
        if (string.IsNullOrWhiteSpace(o.Username)) errors.Add("Mindbody:Username is not configured.");
        if (string.IsNullOrWhiteSpace(o.Password)) errors.Add("Mindbody:Password is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            errors.Add("Mindbody:BaseUrl must be an absolute http(s) URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
