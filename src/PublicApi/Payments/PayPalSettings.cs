using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is hard-coded.</summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }

    /// <summary>Optional override; when set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Fails startup (naming the missing keys, never any value) when the settings cannot work.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add($"{SectionName}:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add($"{SectionName}:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            problems.Add($"{SectionName}:Currency must be a 3-letter ISO 4217 code");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add($"{SectionName}:BaseUrl must be an absolute URL");
        if (string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Environment)
            && !string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            problems.Add($"{SectionName}:Environment '{Environment}' is not supported by the SDK (only Sandbox); set {SectionName}:BaseUrl to target another host");
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join("; ", problems) + ".");
    }

    /// <summary>
    /// Fills the PayPal keys from the PAYPAL_* environment variables when the configuration
    /// (user-secrets, appsettings, PayPal__* variables) did not supply them.
    /// </summary>
    public static void AddEnvironmentFallbacks(ConfigurationManager configuration)
    {
        var map = new Dictionary<string, string>
        {
            ["PayPal:ClientId"] = "PAYPAL_CLIENT_ID",
            ["PayPal:ClientSecret"] = "PAYPAL_CLIENT_SECRET",
            ["PayPal:Environment"] = "PAYPAL_ENVIRONMENT",
            ["PayPal:Currency"] = "PAYPAL_CURRENCY",
            ["PayPal:BaseUrl"] = "PAYPAL_BASE_URL",
        };
        var fallbacks = new Dictionary<string, string?>();
        foreach (var (key, variable) in map)
        {
            if (!string.IsNullOrWhiteSpace(configuration[key])) continue;
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) fallbacks[key] = value;
        }
        if (fallbacks.Count > 0) configuration.AddInMemoryCollection(fallbacks);
    }
}
