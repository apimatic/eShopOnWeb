using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    /// <summary>"Sandbox" is the only environment the SDK declares; anything else needs <see cref="BaseUrl"/>.</summary>
    public string? Environment { get; set; }
    /// <summary>ISO-4217 code used for every order.</summary>
    public string? Currency { get; set; }
    /// <summary>Optional override, used verbatim as the API base address for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }

    public bool IsSandbox => string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase);
}
