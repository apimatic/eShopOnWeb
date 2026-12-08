using System;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section. No value is hard-coded; secrets come from user-secrets or the environment.
/// </summary>
public class MaxioSettings
{
    public const string SECTION_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment()
    {
        if (string.IsNullOrWhiteSpace(Environment))
        {
            return ServerEnvironment.Us;
        }

        foreach (var candidate in new[] { ServerEnvironment.Us, ServerEnvironment.Eu })
        {
            if (string.Equals(candidate.Value, Environment.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Maxio:Environment is not a known Maxio environment (expected US or EU).");
    }

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return "Maxio:ApiKey is not configured. Set it with dotnet user-secrets or the configuration system.";
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl)) return "Maxio:Subdomain is not configured. Set it with dotnet user-secrets or the configuration system.";
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.IsWellFormedUriString(BaseUrl, UriKind.Absolute)) return "Maxio:BaseUrl must be an absolute URL when it is set.";
        try { ResolveEnvironment(); } catch (InvalidOperationException e) { return e.Message; }
        return null;
    }
}
