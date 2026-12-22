using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Binds the <c>Maxio:</c> configuration section for the Maxio Advanced Billing
/// subscription capability. Values come from environment configuration and/or .NET
/// user-secrets (<c>MAXIO_API_KEY</c>, <c>MAXIO_SITE_SUBDOMAIN</c>,
/// <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c> in development); no value is ever hard-coded
/// or committed.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio Chargify API key. Feeds BasicAuth username.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (the <c>{site}</c> template variable of the Production/Us
    /// server node, base URL <c>https://{site}.chargify.com</c>).
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family whose members are the subscription plans offered
    /// by this site. Passed to the SDK as <c>handle:&lt;value&gt;</c>.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override: when set, used verbatim as the API base address instead of
    /// the one derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Refuses to start the host when a required setting is missing or blank, instead
    /// of discovering the fault as an <c>AuthSchemeException</c> on the first Maxio
    /// call in production. Names the missing configuration key and never echoes a
    /// value. The BasicAuth password half is the literal <c>"x"</c> required by the
    /// API (present by construction), so only the three keys below are checked.
    /// </summary>
    public static void ValidateOrThrow(MaxioSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it via the MAXIO_API_KEY environment " +
                "variable, .NET user-secrets, or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it via the MAXIO_SITE_SUBDOMAIN " +
                "environment variable, .NET user-secrets, or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it via the " +
                "MAXIO_DEFAULT_PRODUCT_FAMILY environment variable, .NET user-secrets, or " +
                "your secret store before starting the app.");
        }
    }
}