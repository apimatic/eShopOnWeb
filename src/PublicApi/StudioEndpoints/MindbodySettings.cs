using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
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

public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) failures.Add("Mindbody:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(options.SiteId)) failures.Add("Mindbody:SiteId is not configured.");
        if (string.IsNullOrWhiteSpace(options.Username)) failures.Add("Mindbody:Username is not configured.");
        if (string.IsNullOrWhiteSpace(options.Password)) failures.Add("Mindbody:Password is not configured.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            failures.Add("Mindbody:BaseUrl must be an absolute URL when set.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
