using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a setting is missing or blank (names the key, never the value).</summary>
public class MindbodyOptionsValidator : IValidateOptions<MindbodyOptions>
{
    public ValidateOptionsResult Validate(string? name, MindbodyOptions o)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) errors.Add("Mindbody:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.SiteId)) errors.Add("Mindbody:SiteId is not configured.");
        if (string.IsNullOrWhiteSpace(o.Username)) errors.Add("Mindbody:Username is not configured.");
        if (string.IsNullOrWhiteSpace(o.Password)) errors.Add("Mindbody:Password is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            errors.Add("Mindbody:BaseUrl must be an absolute http(s) URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
