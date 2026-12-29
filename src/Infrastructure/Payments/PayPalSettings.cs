using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. Nothing here has a hard-coded value.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    public static PayPalSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        s.Validate();
        return s;
    }

    /// <summary>Throws (naming the key, never a value) so the host refuses to start misconfigured.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId)) throw new InvalidOperationException("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret)) throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Currency)) throw new InvalidOperationException("PayPal:Currency is not configured.");
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL.");
        }
        else if (!string.Equals(Environment?.Trim(), "Sandbox", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("PayPal:Environment must be 'Sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set.");
        }
    }
}
