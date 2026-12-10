using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

/// <summary>
/// PayPal settings, bound from the <c>PayPal:</c> configuration section. No value is hard-coded: the same build runs
/// against any PayPal account.
/// </summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    /// <summary><c>PayPal:ClientId</c> (env <c>PAYPAL_CLIENT_ID</c>).</summary>
    public string? ClientId { get; set; }

    /// <summary><c>PayPal:ClientSecret</c> (env <c>PAYPAL_CLIENT_SECRET</c>).</summary>
    public string? ClientSecret { get; set; }

    /// <summary><c>PayPal:Environment</c> (env <c>PAYPAL_ENVIRONMENT</c>), e.g. <c>sandbox</c>.</summary>
    public string? Environment { get; set; }

    /// <summary><c>PayPal:Currency</c> (env <c>PAYPAL_CURRENCY</c>), ISO-4217, e.g. <c>USD</c>.</summary>
    public string? Currency { get; set; }

    /// <summary>
    /// <c>PayPal:BaseUrl</c> — optional. When set it is the API base address for every PayPal call, the OAuth token
    /// request included, instead of the environment's address.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>PayPal:AttemptTimeoutSeconds</c> — bound on one HTTP attempt (default 30).</summary>
    public int AttemptTimeoutSeconds { get; set; } = 30;

    /// <summary><c>PayPal:ReadBudgetSeconds</c> — bound on a whole read including retries (default 45).</summary>
    public int ReadBudgetSeconds { get; set; } = 45;

    public bool IsSandbox => string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase);

    /// <summary>The base URL calls go to, or null for the SDK's sandbox default.</summary>
    public string? EffectiveBaseUrl => string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl.Trim().TrimEnd('/');

    /// <summary>
    /// Every problem with the settings, naming the configuration key — never the value.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) errors.Add($"{SectionName}:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret)) errors.Add($"{SectionName}:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Environment)) errors.Add($"{SectionName}:Environment is not configured.");
        if (string.IsNullOrWhiteSpace(Currency))
            errors.Add($"{SectionName}:Currency is not configured.");
        else if (Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsAsciiLetter))
            errors.Add($"{SectionName}:Currency must be a 3-letter ISO-4217 code.");

        if (EffectiveBaseUrl is not null &&
            (!Uri.TryCreate(EffectiveBaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
            errors.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL.");

        // The SDK declares only the sandbox environment; any other environment needs its address supplied explicitly
        // so live traffic can never silently go to (or come from) the sandbox.
        if (!string.IsNullOrWhiteSpace(Environment) && !IsSandbox && EffectiveBaseUrl is null)
            errors.Add($"{SectionName}:Environment '{Environment.Trim()}' requires {SectionName}:BaseUrl (only 'sandbox' has a built-in address).");

        if (AttemptTimeoutSeconds is < 1 or > 120) errors.Add($"{SectionName}:AttemptTimeoutSeconds must be 1-120.");
        if (ReadBudgetSeconds is < 1 or > 300) errors.Add($"{SectionName}:ReadBudgetSeconds must be 1-300.");
        return errors;
    }

    public void EnsureValid()
    {
        var errors = Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException(
                "PayPal is not configured correctly; refusing to start. " + string.Join(" ", errors) +
                " Supply the values through user-secrets, environment variables or your secret store.");
    }
}
