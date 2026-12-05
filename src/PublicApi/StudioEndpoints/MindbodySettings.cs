using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The `Mindbody:` configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    /// <summary>Optional override of the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Missing Mindbody settings: " + string.Join(", ", missing) +
                ". Set them with dotnet user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl)) s.BaseUrl = null;
        return s;
    }
}
