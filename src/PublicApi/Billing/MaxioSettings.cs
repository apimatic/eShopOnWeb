using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = new MaxioSettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"],
            Subdomain = configuration[$"{SECTION}:Subdomain"],
            Environment = configuration[$"{SECTION}:Environment"],
            BaseUrl = configuration[$"{SECTION}:BaseUrl"],
        };
        settings.Validate();
        return settings;
    }

    /// <summary>Fails fast (host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        ParseEnvironment();
    }

    /// <summary>True for the EU Maxio region; every other accepted value (US, sandbox, ...) uses the US host.</summary>
    public bool IsEu => ParseEnvironment();

    private bool ParseEnvironment()
    {
        var value = Environment?.Trim();
        if (string.IsNullOrEmpty(value)) return false;
        switch (value.ToLowerInvariant())
        {
            case "eu": return true;
            case "us":
            case "sandbox":
            case "test":
            case "production":
                return false;
            default:
                throw new InvalidOperationException("Maxio:Environment must be one of US or EU.");
        }
    }
}
