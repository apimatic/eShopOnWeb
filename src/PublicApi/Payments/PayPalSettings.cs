using System.Linq;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is hard-coded.</summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }

    /// <summary>Optional override: used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout of a single HTTP call to PayPal.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Total budget for one gateway operation, including SDK retries.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Upper bound on saved cards per shopper (the vault listing exposes at most 50).</summary>
    public int MaxSavedCardsPerShopper { get; set; } = 20;

    /// <summary>Checks every part of the configuration; the host refuses to start when this throws.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add($"{SectionName}:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add($"{SectionName}:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsLetter))
            problems.Add($"{SectionName}:Currency must be a 3-letter ISO currency code");

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                problems.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL");
        }
        else if (!IsSandbox)
        {
            // The SDK declares no environment other than the sandbox, so any other target needs an explicit base address.
            problems.Add($"{SectionName}:Environment '{Environment}' is not supported by the SDK; set {SectionName}:BaseUrl for non-sandbox targets");
        }

        if (problems.Count > 0)
            throw new InvalidOperationException("Invalid PayPal configuration: " + string.Join("; ", problems) + ".");
    }

    public bool IsSandbox => string.IsNullOrWhiteSpace(Environment) || string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase);
    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}
