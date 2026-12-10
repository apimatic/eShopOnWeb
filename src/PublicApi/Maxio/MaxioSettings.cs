using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The <c>Maxio:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is the API base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var settings = new MaxioSettings
        {
            ApiKey = section["ApiKey"],
            Subdomain = section["Subdomain"],
            Environment = section["Environment"],
            BaseUrl = section["BaseUrl"],
        };
        settings.Validate();
        return settings;
    }

    /// <summary>Fails fast: every part is checked on its own, a blank part is as bad as a missing one.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Configuration 'Maxio:ApiKey' is missing or blank.");
        if (!IsEu && !string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configuration 'Maxio:Environment' must be 'US' or 'EU'.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Configuration 'Maxio:Subdomain' is missing or blank (and 'Maxio:BaseUrl' is not set).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out _))
            throw new InvalidOperationException("Configuration 'Maxio:BaseUrl' is not an absolute URL.");
    }

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}
