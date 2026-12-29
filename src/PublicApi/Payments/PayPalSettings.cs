using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is hard-coded.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    public static PayPalSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();
        return settings;
    }

    public bool IsSandbox => string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase);

    /// <summary>Refuses to start the host on a missing or unusable setting. Never echoes a value.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsLetter))
            problems.Add("PayPal:Currency must be a 3-letter currency code");
        if (string.IsNullOrWhiteSpace(Environment))
            problems.Add("PayPal:Environment is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add("PayPal:BaseUrl must be an absolute URL");
        if (!string.IsNullOrWhiteSpace(Environment) && !IsSandbox && string.IsNullOrWhiteSpace(BaseUrl))
            problems.Add("PayPal:Environment is not 'sandbox': PayPal:BaseUrl must name the API base address");
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration invalid: " + string.Join("; ", problems));
        Currency = Currency!.Trim().ToUpper(CultureInfo.InvariantCulture);
    }
}
