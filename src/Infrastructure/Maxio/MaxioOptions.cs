using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section. Secret values come from
/// user-secrets (development) or the environment / a secret store (deployed).
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional absolute API base address. When set it is used as-is instead of
    /// deriving <c>https://{subdomain}.chargify.com</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public string GetRequiredApiKey()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new BillingConfigurationException(
                "Maxio:ApiKey is not configured. Set it in user-secrets or the environment.");
        }

        return ApiKey;
    }

    public string GetRequiredProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new BillingConfigurationException(
                "Maxio:ProductFamilyHandle is not configured. Set it in user-secrets or the environment.");
        }

        return ProductFamilyHandle;
    }

    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(EnsureTrailingSlash(BaseUrl), UriKind.Absolute, out var overrideUri))
            {
                throw new BillingConfigurationException(
                    "Maxio:BaseUrl must be an absolute URI when it is set.");
            }

            return overrideUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new BillingConfigurationException(
                "Maxio:Subdomain is required when Maxio:BaseUrl is not set.");
        }

        return new Uri($"https://{Subdomain}.chargify.com/");
    }

    private static string EnsureTrailingSlash(string value) =>
        value.EndsWith('/') ? value : value + "/";
}

internal static class MaxioConstants
{
    public const string ApiKeyPassword = "X";
    public const int DefaultPageSize = 100;
}