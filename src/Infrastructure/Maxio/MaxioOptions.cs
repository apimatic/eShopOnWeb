using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the
/// "Maxio" configuration section. Values must never be hard-coded; the same
/// build has to run against different Maxio sites and catalogs.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio site API key (sent as the Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain. The API base URL defaults to
    /// https://{Subdomain}.chargify.com unless <see cref="BaseUrl"/> overrides it.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscription plans.
    /// Referenced by handle (not numeric id) because handles are stable across
    /// catalog re-seeds while ids are not.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used
    /// verbatim instead of deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address, throwing
    /// <see cref="BillingNotConfiguredException"/> when the configuration is
    /// incomplete. Only configuration key names appear in the error message —
    /// never values.
    /// </summary>
    public Uri ResolveBaseUrl()
    {
        Validate();

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl.TrimEnd('/'), UriKind.Absolute, out var overridden))
            {
                return overridden;
            }

            throw new BillingNotConfiguredException(
                $"Maxio:{nameof(BaseUrl)} is not a valid absolute URL.");
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }

    public void Validate()
    {
        var missing = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            missing.Add($"Maxio:{nameof(ApiKey)}");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            missing.Add($"Maxio:{nameof(ProductFamilyHandle)}");
        }

        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            missing.Add($"Maxio:{nameof(Subdomain)} (or set Maxio:{nameof(BaseUrl)})");
        }

        if (missing.Count > 0)
        {
            throw new BillingNotConfiguredException(
                $"Subscription billing is not configured. Missing configuration: {string.Join(", ", missing)}.");
        }
    }
}