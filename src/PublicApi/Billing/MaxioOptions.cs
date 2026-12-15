using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings for the Maxio Advanced Billing integration, bound from the "Maxio" section.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Refuses to start the host when a required Maxio setting is missing or malformed.
    /// </summary>
    public static void Validate(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it with .NET user-secrets or the deployment secret store.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        }

        var environment = options.Environment?.Trim();
        if (!string.Equals(environment, "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http or https URL.");
            }
        }
    }

    /// <summary>
    /// Accepts a bare subdomain or a host and returns just the site label.
    /// </summary>
    public static string NormalizeSubdomain(string? subdomain)
    {
        var value = (subdomain ?? string.Empty).Trim().TrimEnd('/');
        var schemeIndex = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            value = value[(schemeIndex + 3)..];
        }

        var slashIndex = value.IndexOf('/');
        if (slashIndex >= 0)
        {
            value = value[..slashIndex];
        }

        foreach (var suffix in new[] { ".ebilling.maxio.com", ".chargify.com" })
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length];
                break;
            }
        }

        return value;
    }
}
