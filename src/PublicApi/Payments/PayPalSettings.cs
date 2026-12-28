using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds and validates. Throws (refusing to start the host) naming the missing key, never its value.</summary>
    public static PayPalSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        void Require(string value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{SectionName}:{key} is not configured. Set it with user-secrets or another configuration source.");
        }
        Require(s.ClientId, nameof(ClientId));
        Require(s.ClientSecret, nameof(ClientSecret));
        Require(s.Currency, nameof(Currency));
        s.Currency = s.Currency.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            s.BaseUrl = null;
            Require(s.Environment, nameof(Environment));
            if (!s.Environment.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{SectionName}:{nameof(Environment)} '{s.Environment}' is not supported by the PayPal SDK (sandbox only); set {SectionName}:{nameof(BaseUrl)} to target another API host.");
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} is not an absolute URL.");
        }
        return s;
    }
}
