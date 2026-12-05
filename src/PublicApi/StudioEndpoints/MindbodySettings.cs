using System.Linq;
using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Settings of the <c>Mindbody:</c> configuration section. No value is ever hard-coded.</summary>
public sealed record MindbodySettings(string ApiKey, string SiteId, string Username, string Password, string? BaseUrl)
{
    public const string Section = "Mindbody";

    /// <summary>Reads and validates the section; throws at startup naming each missing key (never a value).</summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        string? Read(string key) => configuration[$"{Section}:{key}"];

        var missing = new[] { "ApiKey", "SiteId", "Username", "Password" }
            .Where(k => string.IsNullOrWhiteSpace(Read(k)))
            .Select(k => $"{Section}:{k}")
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Mindbody is not configured. Missing: {string.Join(", ", missing)}. Set them with user-secrets or environment variables (Mindbody__ApiKey style).");
        }

        if (!int.TryParse(Read("SiteId")!.Trim(), out _))
        {
            throw new InvalidOperationException($"{Section}:SiteId must be an integer.");
        }

        var baseUrl = Read("BaseUrl");
        return new MindbodySettings(
            Read("ApiKey")!.Trim(), Read("SiteId")!.Trim(), Read("Username")!, Read("Password")!,
            string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim());
    }
}
