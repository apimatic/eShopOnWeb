using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string Section = "Mindbody";

    public string ApiKey { get; init; } = string.Empty;
    public string SiteId { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    /// <summary>Optional override of the API base address, used verbatim when set.</summary>
    public string? BaseUrl { get; init; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = new MindbodySettings
        {
            ApiKey = configuration[$"{Section}:ApiKey"] ?? string.Empty,
            SiteId = configuration[$"{Section}:SiteId"] ?? string.Empty,
            Username = configuration[$"{Section}:Username"] ?? string.Empty,
            Password = configuration[$"{Section}:Password"] ?? string.Empty,
            BaseUrl = configuration[$"{Section}:BaseUrl"],
        };

        // Fail fast: every part of the credential is needed, and a blank part is as bad as a missing one.
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{Section}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{Section}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{Section}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{Section}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody is not configured. Set the following settings (user-secrets or environment): " +
                string.Join(", ", missing));
        }

        return settings;
    }
}
