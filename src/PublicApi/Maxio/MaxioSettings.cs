using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Settings from the "Maxio:" configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = new MaxioSettings
        {
            ApiKey = configuration[$"{SectionName}:ApiKey"],
            Subdomain = configuration[$"{SectionName}:Subdomain"],
            Environment = configuration[$"{SectionName}:Environment"],
            BaseUrl = configuration[$"{SectionName}:BaseUrl"],
        };
        s.Validate();
        return s;
    }

    /// <summary>Fail fast at startup: refuse to run with a missing or blank setting.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Configuration 'Maxio:ApiKey' is missing or blank.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Configuration 'Maxio:Subdomain' is missing or blank (and 'Maxio:BaseUrl' is not set).");
        ParseEnvironment();
    }

    public MaxioAdvancedBilling.Servers.ServerEnvironment ParseEnvironment()
    {
        var value = Environment?.Trim();
        if (string.Equals(value, "us", StringComparison.OrdinalIgnoreCase))
            return MaxioAdvancedBilling.Servers.ServerEnvironment.Us;
        if (string.Equals(value, "eu", StringComparison.OrdinalIgnoreCase))
            return MaxioAdvancedBilling.Servers.ServerEnvironment.Eu;
        throw new InvalidOperationException("Configuration 'Maxio:Environment' must be 'US' or 'EU'.");
    }
}
