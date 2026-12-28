using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section. Nothing here has a hard-coded value:
/// credentials and the catalog come from user-secrets / environment / the deployment's secret store.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional, "Us" (default) or "Eu".</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Optional payment collection method sent when creating a subscription (e.g. "remittance" or "invoice"),
    /// for plans that must not require a card. Must suit the site's billing architecture; unset = Maxio's default.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Upper bound for one whole Maxio-facing operation (all attempts and retries).</summary>
    public int CallBudgetSeconds { get; set; } = 60;

    /// <summary>Upper bound for a single HTTP attempt.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 30;

    public bool TryGetEnvironment(out MaxioAdvancedBilling.Servers.ServerEnvironment environment)
    {
        environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us;
        if (string.IsNullOrWhiteSpace(Environment)) return true;
        return Enum.TryParse(Environment.Trim(), ignoreCase: true, out environment)
               && Enum.IsDefined(environment);
    }
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings s)
    {
        // Names the missing key, never echoes a value.
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) failures.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(s.Subdomain)) failures.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!s.TryGetEnvironment(out _)) failures.Add("Maxio:Environment must be 'Us' or 'Eu'.");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl)
            && !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")))
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        if (s.CallBudgetSeconds <= 0) failures.Add("Maxio:CallBudgetSeconds must be positive.");
        if (s.AttemptTimeoutSeconds <= 0) failures.Add("Maxio:AttemptTimeoutSeconds must be positive.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
