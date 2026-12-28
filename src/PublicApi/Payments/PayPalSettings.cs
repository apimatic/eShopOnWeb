using System;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Settings bound from the "PayPal" configuration section. Nothing is hard-coded: the same build runs
/// against any PayPal account. Values come from user-secrets / environment / any IConfiguration source.
/// </summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;

    /// <summary>Optional override: used for every PayPal call (token request included) instead of the environment default.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Binds the section; where a key is absent, the deployment's plain PAYPAL_* variable is accepted
    /// as a fallback so the same variables a CI host exports work without extra mapping.
    /// </summary>
    public static PayPalSettings Load(IConfiguration configuration)
    {
        var settings = new PayPalSettings();
        configuration.GetSection(SectionName).Bind(settings);
        settings.ClientId = Pick(settings.ClientId, "PAYPAL_CLIENT_ID");
        settings.ClientSecret = Pick(settings.ClientSecret, "PAYPAL_CLIENT_SECRET");
        settings.Environment = Pick(settings.Environment, "PAYPAL_ENVIRONMENT");
        settings.Currency = Pick(settings.Currency, "PAYPAL_CURRENCY");
        settings.BaseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        return settings;
    }

    private static string Pick(string current, string envName) =>
        !string.IsNullOrWhiteSpace(current) ? current.Trim() : (System.Environment.GetEnvironmentVariable(envName) ?? string.Empty).Trim();

    /// <summary>Refuse to start on missing/blank settings rather than failing on the first payment.</summary>
    public void Validate()
    {
        var missing = new[]
        {
            (string.IsNullOrWhiteSpace(ClientId), "PayPal:ClientId"),
            (string.IsNullOrWhiteSpace(ClientSecret), "PayPal:ClientSecret"),
            (string.IsNullOrWhiteSpace(Environment), "PayPal:Environment"),
            (string.IsNullOrWhiteSpace(Currency), "PayPal:Currency"),
        }.Where(x => x.Item1).Select(x => x.Item2).ToArray();

        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"PayPal is not configured; set {string.Join(", ", missing)} (user-secrets, environment or other configuration source).");
        }

        if (Currency.Length != 3 || !Currency.All(char.IsLetter))
        {
            throw new InvalidOperationException("PayPal:Currency must be a three-letter ISO 4217 code.");
        }

        // This SDK build only declares a sandbox server; anything else must name its host via PayPal:BaseUrl.
        if (!IsSandbox && BaseUrl is null)
        {
            throw new InvalidOperationException(
                $"PayPal:Environment '{Environment}' is not supported by the SDK build (only 'Sandbox'); set PayPal:BaseUrl to target another host.");
        }

        if (BaseUrl is not null && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute URL.");
        }
    }

    public bool IsSandbox => string.Equals(Environment, "sandbox", StringComparison.OrdinalIgnoreCase);

    public string CurrencyCode => Currency.ToUpperInvariant();
}
