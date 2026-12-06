using System;
using System.Collections.Generic;
using System.Linq;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section (user-secrets, environment, ...). No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override: when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ServerEnvironment =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;

    /// <summary>Every part is checked on its own: a blank part is not a missing one. Never echoes a value.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add("Maxio:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(Subdomain)) problems.Add("Maxio:Subdomain is not configured");
        if (string.IsNullOrWhiteSpace(Environment)) problems.Add("Maxio:Environment is not configured");
        else if (!new[] { "US", "EU" }.Contains(Environment.Trim(), StringComparer.OrdinalIgnoreCase))
            problems.Add("Maxio:Environment must be US or EU");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            problems.Add("Maxio:BaseUrl must be an absolute URL");
        return problems;
    }
}
