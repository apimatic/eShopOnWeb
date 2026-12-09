using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads the <c>Mindbody:</c> configuration section on demand, so a rotated secret needs no restart.</summary>
public sealed class MindbodySettings
{
    public const string Section = "Mindbody";

    private readonly IConfiguration _configuration;

    public MindbodySettings(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public string ApiKey => _configuration[$"{Section}:ApiKey"] ?? string.Empty;
    public string SiteId => _configuration[$"{Section}:SiteId"] ?? string.Empty;
    public string Username => _configuration[$"{Section}:Username"] ?? string.Empty;
    public string Password => _configuration[$"{Section}:Password"] ?? string.Empty;
    public string? BaseUrl
    {
        get
        {
            var value = _configuration[$"{Section}:BaseUrl"];
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    /// <summary>Refuses to start when a required setting is blank (names the key, never the value).</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{Section}:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{Section}:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{Section}:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{Section}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Mindbody is not configured. Set: {string.Join(", ", missing)} (user-secrets or environment).");
        }

        if (BaseUrl is { } url && !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{Section}:BaseUrl must be an absolute URL when set.");
        }
    }
}
