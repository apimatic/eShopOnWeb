using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

/// <summary>
/// Bound from the <c>PayPal</c> configuration section. Values come from configuration only (user-secrets,
/// environment, a secret store) — none is hard-coded.
/// </summary>
public sealed class PayPalSettings : IPaymentSettings
{
    public const string SectionName = "PayPal";

    /// <summary>PayPal:ClientId — REST app client id (from PAYPAL_CLIENT_ID).</summary>
    public string? ClientId { get; set; }

    /// <summary>PayPal:ClientSecret — REST app secret (from PAYPAL_CLIENT_SECRET).</summary>
    public string? ClientSecret { get; set; }

    /// <summary>PayPal:Environment — "sandbox" (from PAYPAL_ENVIRONMENT).</summary>
    public string? Environment { get; set; }

    /// <summary>PayPal:Currency — ISO-4217 code every order is charged in (from PAYPAL_CURRENCY).</summary>
    public string? Currency { get; set; }

    /// <summary>
    /// PayPal:BaseUrl — optional. When set, used verbatim as the base address of every PayPal call,
    /// the OAuth token request included, instead of the environment's address.
    /// </summary>
    public string? BaseUrl { get; set; }

    string IPaymentSettings.Currency => Currency!.Trim().ToUpperInvariant();

    public bool IsSandbox => string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase);

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Refuses to start the host with missing or malformed PayPal settings. Messages name the key, never the value.
/// </summary>
public sealed class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    private static readonly Regex CurrencyPattern = new("^[A-Za-z]{3}$", RegexOptions.Compiled);
    private static readonly string[] KnownEnvironments = { "sandbox", "live", "production" };

    public ValidateOptionsResult Validate(string? name, PayPalSettings options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ClientId))
            failures.Add("PayPal:ClientId is not configured (set it via user-secrets or the PAYPAL_CLIENT_ID environment variable).");
        if (string.IsNullOrWhiteSpace(options.ClientSecret))
            failures.Add("PayPal:ClientSecret is not configured (set it via user-secrets or the PAYPAL_CLIENT_SECRET environment variable).");
        if (string.IsNullOrWhiteSpace(options.Currency) || !CurrencyPattern.IsMatch(options.Currency.Trim()))
            failures.Add("PayPal:Currency must be a three-letter ISO-4217 code (set it via user-secrets or PAYPAL_CURRENCY).");

        if (string.IsNullOrWhiteSpace(options.Environment))
        {
            failures.Add("PayPal:Environment is not configured (set it via user-secrets or PAYPAL_ENVIRONMENT, e.g. sandbox).");
        }
        else if (Array.IndexOf(KnownEnvironments, options.Environment.Trim().ToLowerInvariant()) < 0)
        {
            failures.Add("PayPal:Environment must be 'sandbox' (or 'live' together with PayPal:BaseUrl).");
        }
        else if (!options.IsSandbox && !options.HasBaseUrl)
        {
            // The PayPal Server SDK in use declares only a Sandbox environment (ServerEnvironment.Sandbox).
            failures.Add("PayPal:Environment is not 'sandbox': the PayPal SDK in use only knows the sandbox address, so PayPal:BaseUrl must name the live API base address.");
        }

        if (options.HasBaseUrl
            && (!Uri.TryCreate(options.BaseUrl!.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
        {
            failures.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}
