using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public class MindbodyOptionsValidator : IValidateOptions<MindbodyOptions>
{
    public ValidateOptionsResult Validate(string? name, MindbodyOptions o)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId) || !int.TryParse(o.SiteId, out _)) missing.Add("Mindbody:SiteId (integer)");
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add("Mindbody:Password");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            missing.Add("Mindbody:BaseUrl (absolute URL)");
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings missing or invalid: " + string.Join(", ", missing));
    }
}
