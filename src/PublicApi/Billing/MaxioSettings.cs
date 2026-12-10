using System;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Throws when the settings cannot produce a working client. Names keys, never values.</summary>
    public void EnsureValid()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is not an absolute URL.");
        ResolveEnvironment();
    }

    public ServerEnvironment ResolveEnvironment()
    {
        switch (Environment!.Trim().ToLowerInvariant())
        {
            case "eu":
                return ServerEnvironment.Eu;
            // The SDK declares only US and EU hosts; sandbox/test sites live on the same hosts.
            case "us":
            case "sandbox":
            case "test":
            case "production":
            case "live":
                return ServerEnvironment.Us;
            default:
                throw new InvalidOperationException("Maxio:Environment is not a recognised value (us, eu, sandbox, test, production, live).");
        }
    }
}
