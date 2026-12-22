using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration.
/// Bound from the "Maxio" configuration section. Values may come from
/// appsettings, .NET user-secrets, or environment variables
/// (e.g. Maxio__ApiKey). No credential values are stored in the repository.
/// </summary>
public class MaxioOptions
{
    public const string ConfigurationSectionName = "Maxio";

    /// <summary>
    /// Maxio API key. Sent as the username of HTTP Basic authentication
    /// (Maxio's documented convention uses the literal password "x").
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (e.g. the part before ".chargify.com" in the site URL).
    /// Used to derive the API base address unless <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the Maxio product family that contains the subscribable plans.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the Maxio API base address. When set, it is used
    /// verbatim instead of deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set,
    /// otherwise https://{Subdomain}.chargify.com (Maxio Advanced Billing, US hosting).
    /// Returns null when neither is configured.
    /// </summary>
    public Uri? ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl) && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var configured))
        {
            return configured;
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return new Uri($"https://{Subdomain.Trim()}.chargify.com");
        }

        return null;
    }
}