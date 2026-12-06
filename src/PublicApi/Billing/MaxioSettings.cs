using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section. Nothing here has a built-in value.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new MaxioSettings
        {
            ApiKey = section["ApiKey"],
            Subdomain = section["Subdomain"],
            Environment = section["Environment"],
            BaseUrl = section["BaseUrl"],
        };
    }

    /// <summary>Refuses to start the host when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured.");
        if (!IsEu && !IsUs)
            throw new InvalidOperationException("Maxio:Environment must be one of: us, eu, sandbox, test, production.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");
    }

    public bool IsEu => string.Equals(Environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase);

    // The SDK declares no sandbox environment: a sandbox is a test-mode site on the US host.
    public bool IsUs => Environment is not null &&
        Environment.Trim().ToLowerInvariant() is "us" or "sandbox" or "test" or "production";
}
