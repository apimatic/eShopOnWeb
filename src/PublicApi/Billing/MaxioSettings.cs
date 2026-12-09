using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Refuses a missing or blank part. Never echoes a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");
        if (!string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                throw new InvalidOperationException("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
        }
        else if (!Uri.TryCreate(BaseUrl.Replace("{site}", "site"), UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl is not an absolute URL.");
        }
    }
}
