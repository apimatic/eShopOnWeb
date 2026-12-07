using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The Mindbody settings, bound from the "Mindbody" configuration section.
/// </summary>
public class MindbodyOptions
{
    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        Require(ApiKey, "Mindbody:ApiKey");
        Require(SiteId, "Mindbody:SiteId");
        Require(Username, "Mindbody:Username");
        Require(Password, "Mindbody:Password");
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"{key} is not configured. Set it with .NET user-secrets, the Mindbody configuration section, or the MINDBODY_* environment variables before starting the app.");
        }
    }
}
