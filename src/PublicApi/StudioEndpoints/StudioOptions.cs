using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class StudioOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a Mindbody setting is missing or blank (a blank part is not a present one).</summary>
public class StudioOptionsValidator : IValidateOptions<StudioOptions>
{
    public ValidateOptionsResult Validate(string? name, StudioOptions o)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) errors.Add("Mindbody:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.SiteId)) errors.Add("Mindbody:SiteId is not configured.");
        else if (!int.TryParse(o.SiteId, out _)) errors.Add("Mindbody:SiteId must be a number.");
        if (string.IsNullOrWhiteSpace(o.Username)) errors.Add("Mindbody:Username is not configured.");
        if (string.IsNullOrWhiteSpace(o.Password)) errors.Add("Mindbody:Password is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            errors.Add("Mindbody:BaseUrl must be an absolute URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
