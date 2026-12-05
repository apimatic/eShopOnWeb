using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the "Mindbody:" configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add($"{SECTION}:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add($"{SECTION}:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add($"{SECTION}:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add($"{SECTION}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with .NET user-secrets or Mindbody__* environment variables.");
        }
        return s;
    }
}

/// <summary>A refusal the endpoint turns into an HTTP status and a reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    public StudioException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
