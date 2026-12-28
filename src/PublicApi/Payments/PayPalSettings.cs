using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section (ClientId, ClientSecret, Environment, Currency, BaseUrl).</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address for every call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;
    /// <summary>Total budget of one PayPal call (all attempts).</summary>
    public int CallBudgetSeconds { get; set; } = 45;

    public int CurrencyDecimals => CurrencyCode is "JPY" or "HUF" or "TWD" ? 0 : 2;
    public string CurrencyCode => (Currency ?? string.Empty).Trim().ToUpperInvariant();

    public string Format(decimal amount) =>
        Math.Round(amount, CurrencyDecimals, MidpointRounding.AwayFromZero).ToString("F" + CurrencyDecimals, CultureInfo.InvariantCulture);

    /// <summary>Returns an error message (never including a secret value) or null when valid.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId)) return "PayPal:ClientId is not configured.";
        if (string.IsNullOrWhiteSpace(ClientSecret)) return "PayPal:ClientSecret is not configured.";
        if (string.IsNullOrWhiteSpace(Environment)) return "PayPal:Environment is not configured.";
        if (CurrencyCode.Length != 3) return "PayPal:Currency must be a 3-letter currency code.";
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            return "PayPal:BaseUrl must be an absolute http(s) URL.";
        if (string.IsNullOrWhiteSpace(BaseUrl) && !string.Equals(Environment!.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            return "PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl is set.";
        return null;
    }
}

public enum PayPalFailure
{
    /// <summary>PayPal refused the request (4xx the caller may act on).</summary>
    Rejected,
    NotFound,
    Conflict,
    /// <summary>PayPal or our credentials are unavailable (5xx / auth).</summary>
    Unavailable,
    /// <summary>The write may or may not have happened.</summary>
    UnknownOutcome,
}

public class PayPalException : Exception
{
    public PayPalException(PayPalFailure kind, string message, int? status = null, string? issue = null, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind; Status = status; Issue = issue; DebugId = debugId;
    }
    public PayPalFailure Kind { get; }
    public int? Status { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
}

/// <summary>Business-rule failure surfaced to the caller with an HTTP status.</summary>
public class PaymentRuleException : Exception
{
    public PaymentRuleException(int status, string message) : base(message) { Status = status; }
    public int Status { get; }
}
