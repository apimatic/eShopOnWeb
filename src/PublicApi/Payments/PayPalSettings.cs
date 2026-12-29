using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is hard-coded anywhere.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is the API base address for every PayPal call, including the token request.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds and validates; throws (so the host refuses to start) when a required key is missing or blank.</summary>
    public static PayPalSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        Require(s.ClientId, "PayPal:ClientId");
        Require(s.ClientSecret, "PayPal:ClientSecret");
        Require(s.Environment, "PayPal:Environment");
        Require(s.Currency, "PayPal:Currency");

        s.Currency = s.Currency.Trim().ToUpperInvariant();
        if (s.Currency.Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a three-letter ISO 4217 code.");

        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            s.BaseUrl = null;
            if (!s.Environment.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "PayPal:Environment must be 'Sandbox' (the only environment the PayPal SDK declares), or PayPal:BaseUrl must be set.");
        }
        else if (!Uri.TryCreate(s.BaseUrl.Trim(), UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute URL when set.");
        }
        else
        {
            s.BaseUrl = s.BaseUrl.Trim();
        }

        return s;
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{key} is not configured. Set it via user-secrets, an environment variable or your secret store before starting the app.");
    }
}
