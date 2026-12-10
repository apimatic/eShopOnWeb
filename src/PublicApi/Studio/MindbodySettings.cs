using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the "Mindbody:" configuration section. No values are defaulted or hard-coded.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public int SiteIdNumber => int.Parse(SiteId!, CultureInfo.InvariantCulture);
}

public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(options.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(options.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(options.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            return ValidateOptionsResult.Fail("Missing Mindbody settings: " + string.Join(", ", missing) +
                ". Set them through .NET user-secrets or the environment (Mindbody__ApiKey, ...).");

        if (!int.TryParse(options.SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return ValidateOptionsResult.Fail("Mindbody:SiteId must be a whole number.");

        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            return ValidateOptionsResult.Fail("Mindbody:BaseUrl, when set, must be an absolute URL.");

        return ValidateOptionsResult.Success;
    }
}
