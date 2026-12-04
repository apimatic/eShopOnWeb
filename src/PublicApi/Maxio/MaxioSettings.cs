using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl).
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws when the host cannot talk to Maxio, so it refuses to start rather than failing on first use.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it through user-secrets or the environment.");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it through user-secrets or the environment.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        }

        ResolveEnvironment();
    }

    public MaxioAdvancedBilling.Servers.ServerEnvironment ResolveEnvironment()
    {
        var value = Environment?.Trim();
        if (string.IsNullOrEmpty(value)
            || value.Equals("US", StringComparison.OrdinalIgnoreCase)
            || value.Equals("sandbox", StringComparison.OrdinalIgnoreCase)
            || value.Equals("test", StringComparison.OrdinalIgnoreCase)
            || value.Equals("production", StringComparison.OrdinalIgnoreCase))
        {
            // A sandbox is a test-mode site on the US host: it is chosen by subdomain + key, not by a server environment.
            return MaxioAdvancedBilling.Servers.ServerEnvironment.Us;
        }

        if (value.Equals("EU", StringComparison.OrdinalIgnoreCase))
        {
            return MaxioAdvancedBilling.Servers.ServerEnvironment.Eu;
        }

        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }
}
