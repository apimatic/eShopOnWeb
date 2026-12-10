using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// Bound from the <c>PayPal:</c> configuration section. Values come from configuration only (user-secrets in
/// development, environment / a secret store in deployment) — none are hard-coded.
/// </summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    /// <summary>PayPal:ClientId — REST app client id.</summary>
    public string? ClientId { get; set; }

    /// <summary>PayPal:ClientSecret — REST app secret.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>PayPal:Environment — "sandbox" (the only environment the SDK declares).</summary>
    public string? Environment { get; set; }

    /// <summary>PayPal:Currency — ISO 4217 code every order is charged in.</summary>
    public string? Currency { get; set; }

    /// <summary>
    /// PayPal:BaseUrl — optional. When set, used verbatim as the base address of every PayPal call, including the
    /// OAuth token request, instead of the environment's default host.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for a PayPal HTTP request.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound for one gateway operation, including the SDK's retries and the token fetch.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(75);

    /// <summary>Upper bound for a whole reconciliation report.</summary>
    public TimeSpan ReportBudget { get; set; } = TimeSpan.FromSeconds(110);

    /// <summary>Most transaction-search pages one report will read before it reports itself incomplete.</summary>
    public int MaxReportPages { get; set; } = 100;

    public bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);

    /// <summary>Returns the configuration problems, naming the missing key — never echoing a value.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || !Regex.IsMatch(Currency, "^[A-Z]{3}$"))
        {
            errors.Add("PayPal:Currency must be a three-letter ISO 4217 code in upper case (e.g. USD).");
        }
        if (string.IsNullOrWhiteSpace(Environment))
        {
            errors.Add("PayPal:Environment is not configured (expected \"sandbox\").");
        }
        else if (!string.Equals(Environment, "sandbox", StringComparison.OrdinalIgnoreCase) && !HasBaseUrlOverride)
        {
            errors.Add("PayPal:Environment must be \"sandbox\"; any other environment requires PayPal:BaseUrl to name its API host.");
        }
        if (HasBaseUrlOverride
            && (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
        {
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL when it is set.");
        }
        if (RequestTimeout <= TimeSpan.Zero || CallBudget <= TimeSpan.Zero || ReportBudget <= TimeSpan.Zero || MaxReportPages < 1)
        {
            errors.Add("PayPal timeouts and page limits must be positive.");
        }
        return errors;
    }
}
