using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var missing = new[]
            {
                (nameof(options.ApiKey), options.ApiKey),
                (nameof(options.SiteId), options.SiteId),
                (nameof(options.Username), options.Username),
                (nameof(options.Password), options.Password),
            }
            .Where(p => string.IsNullOrWhiteSpace(p.Item2))
            .Select(p => $"{MindbodySettings.SectionName}:{p.Item1}")
            .ToList();

        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            missing.Add($"{MindbodySettings.SectionName}:BaseUrl (must be an absolute URL)");

        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings are missing or invalid: " + string.Join(", ", missing));
    }
}
