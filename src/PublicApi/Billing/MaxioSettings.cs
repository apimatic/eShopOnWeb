using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings read from the "Maxio" configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Fails fast (host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Configuration 'Maxio:ApiKey' is missing or blank.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Configuration 'Maxio:Subdomain' is missing or blank.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Configuration 'Maxio:Environment' is missing or blank.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Configuration 'Maxio:BaseUrl' is not an absolute URL.");
    }
}
