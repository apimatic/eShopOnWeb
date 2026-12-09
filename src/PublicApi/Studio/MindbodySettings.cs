using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
        => configuration.GetSection(SECTION).Get<MindbodySettings>() ?? new MindbodySettings();

    /// <summary>Names (never values) of the keys that are missing or blank.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SECTION}:ApiKey");
        if (string.IsNullOrWhiteSpace(Username)) problems.Add($"{SECTION}:Username");
        if (string.IsNullOrWhiteSpace(Password)) problems.Add($"{SECTION}:Password");
        if (string.IsNullOrWhiteSpace(SiteId) || !int.TryParse(SiteId, out _))
            problems.Add($"{SECTION}:SiteId (must be a number)");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add($"{SECTION}:BaseUrl (must be an absolute URL)");
        return problems;
    }
}

public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var problems = options.Problems();
        return problems.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings are missing or invalid: " + string.Join(", ", problems));
    }
}
