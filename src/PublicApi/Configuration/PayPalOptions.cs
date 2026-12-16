using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Configuration;

public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.Trim();
        }

        var environment = (Environment ?? string.Empty).Trim();
        if (environment.Equals("live", StringComparison.OrdinalIgnoreCase) ||
            environment.Equals("production", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        if (environment.Equals("sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com";
        }

        throw new InvalidOperationException(
            "PayPal:Environment must be configured as 'sandbox' or 'live' when PayPal:BaseUrl is not set.");
    }

    public string RequireCurrency()
    {
        if (string.IsNullOrWhiteSpace(Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        }

        return Currency.Trim().ToUpperInvariant();
    }

    public void RequireCredentials()
    {
        if (string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret))
        {
            throw new InvalidOperationException(
                "PayPal:ClientId and PayPal:ClientSecret must be configured via user-secrets or PAYPAL_CLIENT_ID/PAYPAL_CLIENT_SECRET.");
        }
    }
}

public static class PayPalEnvironmentConfiguration
{
    public static void Apply(IConfiguration configuration)
    {
        SetIfPresent(configuration, "PayPal:ClientId", "PAYPAL_CLIENT_ID");
        SetIfPresent(configuration, "PayPal:ClientSecret", "PAYPAL_CLIENT_SECRET");
        SetIfPresent(configuration, "PayPal:Environment", "PAYPAL_ENVIRONMENT");
        SetIfPresent(configuration, "PayPal:Currency", "PAYPAL_CURRENCY");
    }

    private static void SetIfPresent(IConfiguration configuration, string key, string environmentVariable)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            configuration[key] = value;
        }
    }
}
