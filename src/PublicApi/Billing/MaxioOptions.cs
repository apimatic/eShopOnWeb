using System;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings read from the "Maxio:" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioOptions Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new MaxioOptions
        {
            ApiKey = section["ApiKey"],
            Subdomain = section["Subdomain"],
            Environment = section["Environment"],
            BaseUrl = section["BaseUrl"]
        };
    }

    /// <summary>Fails startup (naming the config key, never the value) when a setting is missing or invalid.</summary>
    public MaxioOptions Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it with user-secrets or your secret store.");
        ResolveEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Maxio:BaseUrl is not an absolute http(s) URL.");
        return this;
    }

    public bool IsEu => ResolveEnvironment() == ServerEnvironment.Eu;

    public ServerEnvironment ResolveEnvironment()
    {
        var value = Environment!.Trim();
        if (string.Equals(value, "Us", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (string.Equals(value, "Eu", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
    }
}
