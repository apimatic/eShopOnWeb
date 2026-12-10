using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

/// <summary>
/// Bound from the <c>PayPal:</c> configuration section. Values come from configuration only (user-secrets,
/// environment, a secret store) — none are hard-coded.
/// </summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    /// <summary>REST app client id (PayPal:ClientId).</summary>
    public string? ClientId { get; set; }

    /// <summary>REST app secret (PayPal:ClientSecret).</summary>
    public string? ClientSecret { get; set; }

    /// <summary>The SDK environment to target (PayPal:Environment), e.g. <c>sandbox</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>ISO-4217 currency orders are charged in (PayPal:Currency).</summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Optional override (PayPal:BaseUrl). When set it is the API base address for every PayPal call,
    /// including the OAuth token request, instead of the environment's default.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for a PayPal HTTP call.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Total budget for one PayPal operation (all attempts, backoff and any token request).</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>SDK retries for retryable failures (reads: also network failures; writes: only 408/425/429/503).</summary>
    public int MaxRetries { get; set; } = 2;

    public ServerEnvironment ResolveEnvironment() =>
        PayPalSettingsValidator.TryParseEnvironment(Environment, out var environment)
            ? environment
            : throw new InvalidOperationException($"{SectionName}:Environment is not a supported PayPal environment.");

    public string ResolvedCurrency => Currency!.Trim().ToUpperInvariant();
}

/// <summary>
/// Refuses to start the host when a PayPal setting is missing, blank or malformed. Messages name the
/// configuration key, never the value.
/// </summary>
public sealed class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    private static readonly Regex CurrencyFormat = new("^[A-Za-z]{3}$", RegexOptions.Compiled);

    public static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        environment = default;
        return !string.IsNullOrWhiteSpace(value)
            && Enum.TryParse(value.Trim(), ignoreCase: true, out environment)
            && Enum.IsDefined(environment);
    }

    public ValidateOptionsResult Validate(string? name, PayPalSettings options)
    {
        var failures = new List<string>();
        var section = PayPalSettings.SectionName;

        if (string.IsNullOrWhiteSpace(options.ClientId))
        {
            failures.Add($"{section}:ClientId is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            failures.Add($"{section}:ClientSecret is not configured.");
        }

        if (!TryParseEnvironment(options.Environment, out _))
        {
            failures.Add($"{section}:Environment must be one of: {string.Join(", ", Enum.GetNames<ServerEnvironment>())}.");
        }

        if (string.IsNullOrWhiteSpace(options.Currency) || !CurrencyFormat.IsMatch(options.Currency.Trim()))
        {
            failures.Add($"{section}:Currency must be a three-letter ISO-4217 code.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl)
            && (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp)))
        {
            failures.Add($"{section}:BaseUrl must be an absolute http(s) URL when set.");
        }

        if (options.AttemptTimeout <= TimeSpan.Zero || options.CallBudget <= TimeSpan.Zero || options.MaxRetries < 0)
        {
            failures.Add($"{section}: AttemptTimeout and CallBudget must be positive and MaxRetries non-negative.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
