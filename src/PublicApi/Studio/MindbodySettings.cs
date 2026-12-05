using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total time one request may spend with Mindbody (all calls of the handler share it).</summary>
    public int TotalBudgetSeconds { get; set; } = 25;

    /// <summary>Time one HTTP attempt may take.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 8;

    /// <summary>How far ahead (days) a class id is looked up to prove it is in the timetable.</summary>
    public int ClassLookupHorizonDays { get; set; } = 60;

    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SECTION).Get<MindbodySettings>() ?? new MindbodySettings();

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SECTION}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SECTION}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SECTION}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SECTION}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets or environment variables (Mindbody__ApiKey, ...).");
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SECTION}:BaseUrl must be an absolute URL when set.");
        }
        if (string.IsNullOrWhiteSpace(settings.BaseUrl)) settings.BaseUrl = null;

        if (settings.TotalBudgetSeconds < 1 || settings.AttemptTimeoutSeconds < 1 || settings.ClassLookupHorizonDays < 1)
        {
            throw new InvalidOperationException("Mindbody tuning values must be positive.");
        }
        return settings;
    }
}
