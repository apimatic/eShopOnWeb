using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a credential part is missing or blank.</summary>
public class MindbodyOptionsValidator : IValidateOptions<MindbodyOptions>
{
    public ValidateOptionsResult Validate(string? name, MindbodyOptions options)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) failures.Add("Mindbody:ApiKey is missing or blank.");
        if (string.IsNullOrWhiteSpace(options.SiteId)) failures.Add("Mindbody:SiteId is missing or blank.");
        else if (!int.TryParse(options.SiteId, out _)) failures.Add("Mindbody:SiteId must be a number.");
        if (string.IsNullOrWhiteSpace(options.Username)) failures.Add("Mindbody:Username is missing or blank.");
        if (string.IsNullOrWhiteSpace(options.Password)) failures.Add("Mindbody:Password is missing or blank.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl)
            && !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                 && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            failures.Add("Mindbody:BaseUrl must be an absolute http(s) URL when set.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
