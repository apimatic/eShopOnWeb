using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) connection.
/// Bound from the "Maxio" configuration section:
///   Maxio:ApiKey              - API key used for HTTP Basic authentication (username; password is "X")
///   Maxio:Subdomain           - Maxio site subdomain, used to derive the API base address
///   Maxio:ProductFamilyHandle - Handle of the product family that holds the subscribable plans
///   Maxio:BaseUrl             - Optional override: when set, used verbatim as the API base address
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when configured,
    /// otherwise https://{Subdomain}.chargify.com.
    /// </summary>
    public Uri ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var trimmed = BaseUrl.Trim().TrimEnd('/');
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) &&
                (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
            {
                return parsed;
            }

            throw new InvalidOperationException(
                $"Maxio:BaseUrl '{BaseUrl}' is not a valid absolute http(s) address.");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Subscription billing is not configured: set Maxio:Subdomain (or Maxio:BaseUrl) to point at a Maxio site.");
        }

        return new Uri($"https://{Subdomain.Trim()}.chargify.com");
    }
}