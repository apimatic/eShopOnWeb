using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section. No value has a default that points at a real site.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret). Supply via user-secrets / environment / a secret store.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional hosting region of the Maxio site: "Us" (default) or "Eu".</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// How new subscriptions are collected: "remittance" (default; invoiced, no card capture needed),
    /// "automatic", "prepaid" or "invoice" (legacy statement sites). Plans here need no payment method on file.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>When true (default) the host probes Maxio at startup and refuses to start if the credentials or product family are wrong.</summary>
    public bool VerifyOnStart { get; set; } = true;

    /// <summary>Per-attempt HTTP timeout, seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for one inbound request, seconds (covers every Maxio call that request makes).</summary>
    public int RequestBudgetSeconds { get; set; } = 45;

    public bool UseEu => string.Equals(Environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase);
}
