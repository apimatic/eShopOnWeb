using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings read from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Reads and validates the section; throws naming the missing key (never a value).</summary>
    public static MaxioSettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SECTION);
        var settings = new MaxioSettings
        {
            ApiKey = section["ApiKey"],
            Subdomain = section["Subdomain"],
            Environment = section["Environment"],
            BaseUrl = section["BaseUrl"]
        };

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add("Maxio:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.Subdomain)) missing.Add("Maxio:Subdomain");
        if (string.IsNullOrWhiteSpace(settings.Environment)) missing.Add("Maxio:Environment");
        if (section["BaseUrl"] is not null && string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            missing.Add("Maxio:BaseUrl (present but blank)");
        }
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio settings are not configured: " + string.Join(", ", missing) +
                ". Set them with dotnet user-secrets or your secret store.");
        }

        if (!Enum.TryParse<MaxioEnvironment>(settings.Environment, ignoreCase: true, out _))
        {
            throw new InvalidOperationException(
                "Maxio:Environment is not one of the accepted values: Us, Eu.");
        }

        return settings;
    }

    public MaxioEnvironment ParsedEnvironment => Enum.Parse<MaxioEnvironment>(Environment!, ignoreCase: true);
}

public enum MaxioEnvironment
{
    Us,
    Eu
}
