using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The Mindbody: configuration section.</summary>
public sealed class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Fails startup, naming the missing configuration KEY (never a value), when a part of the
    /// credentials is missing or blank.
    /// </summary>
    public static void Validate(IConfiguration configuration)
    {
        var missing = new List<string>();
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:{key}"]))
                missing.Add($"{SectionName}:{key}");
        }
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Mindbody settings are not configured: {string.Join(", ", missing)}. Set them with user-secrets or environment variables.");

        if (!int.TryParse(configuration[$"{SectionName}:SiteId"], out _))
            throw new InvalidOperationException($"{SectionName}:SiteId must be a number.");

        var baseUrl = configuration[$"{SectionName}:BaseUrl"];
        if (!string.IsNullOrWhiteSpace(baseUrl) && !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute URL when set.");
    }
}
