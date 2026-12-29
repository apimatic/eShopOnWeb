using System;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalSettings
{
    public const string CONFIG_NAME = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout of one SDK call.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 20;

    /// <summary>Total budget of one SDK call (token request and retries included).</summary>
    public int CallBudgetSeconds { get; set; } = 45;

    /// <summary>Total budget of one multi-call operation (fulfil, reconciliation).</summary>
    public int OperationBudgetSeconds { get; set; } = 120;

    /// <summary>Authorizations older than this are renewed before capture (PayPal's honor period is 3 days).</summary>
    public int HonorPeriodDays { get; set; } = 3;

    /// <summary>Authorizations older than this can no longer be renewed.</summary>
    public int MaxAuthorizationAgeDays { get; set; } = 29;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (user-secrets or PAYPAL_CLIENT_ID).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (user-secrets or PAYPAL_CLIENT_SECRET).");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter currency code (PAYPAL_CURRENCY).");
        if (!string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox' (the SDK declares no other environment).");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}
