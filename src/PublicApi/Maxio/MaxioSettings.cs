using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Settings bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>Optional. How subscriptions without a stored card are collected: remittance (Relationship Invoicing) or invoice (statements).</summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        s.ApiKey = (s.ApiKey ?? string.Empty).Trim();
        s.Subdomain = (s.Subdomain ?? string.Empty).Trim();
        s.ProductFamilyHandle = (s.ProductFamilyHandle ?? string.Empty).Trim();
        s.BaseUrl = string.IsNullOrWhiteSpace(s.BaseUrl) ? null : s.BaseUrl.Trim();

        // Fail fast: names only, never values.
        if (s.ApiKey.Length == 0)
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (s.ProductFamilyHandle.Length == 0)
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (s.BaseUrl is null && s.Subdomain.Length == 0)
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        if (s.BaseUrl is not null &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http/https URL.");
        return s;
    }
}
