using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public sealed record MindbodySettings(string ApiKey, string SiteId, string Username, string Password, string? BaseUrl)
{
    public const string SECTION = "Mindbody";

    /// <summary>Reads the section and refuses to start when a credential is missing or blank.
    /// Only the key names are reported, never values.</summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        string? Get(string key) => configuration[SECTION + ":" + key];
        var missing = new List<string>();
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            if (string.IsNullOrWhiteSpace(Get(key)))
                missing.Add(SECTION + ":" + key);
        }
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets or environment variables.");

        var baseUrl = Get("BaseUrl");
        return new MindbodySettings(Get("ApiKey")!, Get("SiteId")!, Get("Username")!, Get("Password")!,
            string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl);
    }
}
