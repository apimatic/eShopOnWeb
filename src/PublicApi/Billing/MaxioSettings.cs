using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section. No value has a default or lives in the repository:
/// the API key and subdomain come from user-secrets / environment / any other configuration provider.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; init; } = string.Empty;
    public string Subdomain { get; init; } = string.Empty;
    public string Environment { get; init; } = string.Empty;

    /// <summary>Optional override. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; init; }

    /// <summary>
    /// Reads and validates the section. Throws (so the host refuses to start) naming every missing key,
    /// never echoing a value.
    /// </summary>
    public static MaxioSettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var settings = new MaxioSettings
        {
            ApiKey = section["ApiKey"]?.Trim() ?? string.Empty,
            Subdomain = section["Subdomain"]?.Trim() ?? string.Empty,
            Environment = section["Environment"]?.Trim() ?? string.Empty,
            BaseUrl = string.IsNullOrWhiteSpace(section["BaseUrl"]) ? null : section["BaseUrl"]!.Trim(),
        };

        var problems = new List<string>();
        if (settings.ApiKey.Length == 0) problems.Add($"{SectionName}:ApiKey is not configured");
        if (settings.Subdomain.Length == 0) problems.Add($"{SectionName}:Subdomain is not configured");
        if (settings.Environment.Length == 0)
            problems.Add($"{SectionName}:Environment is not configured");
        else if (!settings.Environment.Equals("US", StringComparison.OrdinalIgnoreCase)
                 && !settings.Environment.Equals("EU", StringComparison.OrdinalIgnoreCase))
            problems.Add($"{SectionName}:Environment must be US or EU");
        if (settings.BaseUrl is not null && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            problems.Add($"{SectionName}:BaseUrl must be an absolute URL when set");

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio billing is not configured: " + string.Join("; ", problems) +
                ". Set them with user-secrets, environment variables or another configuration source.");
        }

        return settings;
    }
}
