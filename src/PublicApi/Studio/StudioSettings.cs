using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Every part of the multi-part credential is checked, so a blank one stops the host at startup.</summary>
public sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) failures.Add("Mindbody:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.SiteId)) failures.Add("Mindbody:SiteId is not configured.");
        if (string.IsNullOrWhiteSpace(o.Username)) failures.Add("Mindbody:Username is not configured.");
        if (string.IsNullOrWhiteSpace(o.Password)) failures.Add("Mindbody:Password is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            failures.Add("Mindbody:BaseUrl must be an absolute http(s) URL when set.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
