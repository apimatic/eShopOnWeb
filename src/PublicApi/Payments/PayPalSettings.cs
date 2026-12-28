using System;
using System.Collections.Generic;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is defaulted except tuning knobs.</summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set, used verbatim as the API base address for every PayPal call (incl. the token request).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout of one SDK call.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;
    /// <summary>Total budget of one gateway call (attempts + backoff + token request).</summary>
    public int CallBudgetSeconds { get; set; } = 45;
    /// <summary>Total budget of a whole reconciliation run.</summary>
    public int ReconciliationBudgetSeconds { get; set; } = 120;
    /// <summary>Hard ceiling on windows x pages a reconciliation may read.</summary>
    public int ReconciliationMaxCalls { get; set; } = 200;

    public ServerEnvironment ParsedEnvironment { get; private set; } = ServerEnvironment.Sandbox;

    /// <summary>Fails fast (host refuses to start) when a setting is missing/blank/invalid. Never echoes values.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency)) problems.Add("PayPal:Currency is not configured");
        else if (Currency.Trim().Length != 3) problems.Add("PayPal:Currency must be a 3-letter currency code");
        if (string.IsNullOrWhiteSpace(Environment)) problems.Add("PayPal:Environment is not configured");
        else if (!Enum.TryParse<ServerEnvironment>(Environment.Trim(), ignoreCase: true, out var env))
            problems.Add("PayPal:Environment is not a server environment declared by the PayPal SDK (only 'Sandbox' exists)");
        else ParsedEnvironment = env;
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add("PayPal:BaseUrl is not an absolute URI");
        if (AttemptTimeoutSeconds <= 0 || CallBudgetSeconds <= 0 || ReconciliationBudgetSeconds <= 0 || ReconciliationMaxCalls <= 0)
            problems.Add("PayPal timeout/budget settings must be positive");
        if (problems.Count > 0)
            throw new InvalidOperationException("Invalid PayPal configuration: " + string.Join("; ", problems) + ".");
        Currency = Currency.Trim().ToUpperInvariant();
    }
}
