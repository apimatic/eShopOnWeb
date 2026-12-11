using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. Nothing here is hard-coded: the same build runs
/// against any Maxio site / catalog. ApiKey belongs in user-secrets or the host environment.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; used to derive the API base address.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. Plan handle subscribed to when the caller does not name one.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Optional. Payment collection method sent when subscribing (automatic, remittance, prepaid, invoice).
    /// Defaults to remittance: plans need no card, the customer pays invoices themselves.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Per-attempt timeout for a Maxio call, in seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Budget for one whole PublicApi request that talks to Maxio, in seconds.</summary>
    public int CallBudgetSeconds { get; set; } = 60;

    public void Validate()
    {
        static void Require(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"{CONFIG_NAME}:{key} is not configured. Set it via user-secrets or the environment ({CONFIG_NAME}__{key}) before starting the app.");
            }
        }

        Require(ApiKey, nameof(ApiKey));
        Require(Subdomain, nameof(Subdomain));
        Require(ProductFamilyHandle, nameof(ProductFamilyHandle));
        if (AttemptTimeoutSeconds <= 0 || CallBudgetSeconds <= 0)
        {
            throw new InvalidOperationException($"{CONFIG_NAME}:AttemptTimeoutSeconds and {CONFIG_NAME}:CallBudgetSeconds must be positive.");
        }
    }
}
