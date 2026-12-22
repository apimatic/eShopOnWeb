using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section. Values are never stored in the
/// repository; they come from user-secrets (development) or environment/CI configuration.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio site API key (Basic Auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain. Used to derive the base URL (https://{subdomain}.chargify.com) when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the Maxio Product Family that contains the subscribable plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional full API base address override (e.g. for EU-hosted sites). When set, it is used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the Maxio API base address. <see cref="BaseUrl"/> wins when set; otherwise the address is
    /// derived from <see cref="Subdomain"/>.
    /// </summary>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(BaseUrl!.TrimEnd('/') + "/");
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return new Uri($"https://{Subdomain!.Trim()}.chargify.com/");
        }

        throw new MaxioNotConfiguredException($"{nameof(BaseUrl)} or {nameof(Subdomain)}");
    }
}