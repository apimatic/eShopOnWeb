using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is hard-coded.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) failures.Add("Mindbody:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.SiteId)) failures.Add("Mindbody:SiteId is not configured.");
        else if (!int.TryParse(o.SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            failures.Add("Mindbody:SiteId must be an integer.");
        if (string.IsNullOrWhiteSpace(o.Username)) failures.Add("Mindbody:Username is not configured.");
        if (string.IsNullOrWhiteSpace(o.Password)) failures.Add("Mindbody:Password is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            failures.Add("Mindbody:BaseUrl must be an absolute URL when set.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
