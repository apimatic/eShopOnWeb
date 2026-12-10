using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The <c>Mindbody:</c> configuration section. Nothing here has a default value.
/// </summary>
public sealed class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; init; } = "";
    public string SiteId { get; init; } = "";
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; init; }

    /// <summary>
    /// Reads the section and refuses (throws) when any required part is missing or blank, so the host fails at
    /// start-up rather than on the first booking. Messages name the key, never a value.
    /// </summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var settings = new MindbodySettings
        {
            ApiKey = section["ApiKey"] ?? "",
            SiteId = section["SiteId"] ?? "",
            Username = section["Username"] ?? "",
            Password = section["Password"] ?? "",
            BaseUrl = string.IsNullOrWhiteSpace(section["BaseUrl"]) ? null : section["BaseUrl"],
        };

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody is not configured. Set " + string.Join(", ", missing) +
                " (for example with dotnet user-secrets or the host's configuration).");
        }

        if (settings.BaseUrl != null && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl is not an absolute URL.");
        }

        return settings;
    }
}
