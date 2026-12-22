using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section (see <see cref="SectionName"/>).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio Advanced Billing API key. Sent as the Basic-auth username
    /// (the password is the literal character "x"). Never hard-code this value;
    /// supply it via user-secrets, environment variables, or another secure store.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (e.g. the sandbox site subdomain). Used to derive
    /// the API base URL when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscribable plans
    /// (e.g. "eshop-subscribe"). Handles are stable across Maxio re-seeds,
    /// unlike numeric IDs.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the Maxio API base address. When set, it is used
    /// verbatim instead of deriving a URL from <see cref="Subdomain"/> and
    /// <see cref="Environment"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio environment used to derive the base URL when <see cref="BaseUrl"/>
    /// is not set: "US" (default) uses https://{subdomain}.chargify.com,
    /// "EU" uses https://{subdomain}.ebilling.maxio.com.
    /// </summary>
    public string Environment { get; set; } = "US";

    /// <summary>
    /// Payment collection method used when creating subscriptions. Defaults to
    /// "remittance" (invoice-based billing), which allows subscriptions to be
    /// created on plans that do not require a payment method at signup.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>
    /// Resolves the Maxio API base address: the <see cref="BaseUrl"/> override
    /// when present, otherwise a URL derived from the subdomain and environment.
    /// </summary>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
            }

            // Ensure a trailing slash so relative request URIs combine correctly.
            return parsed.AbsoluteUri.EndsWith("/") ? parsed : new Uri(parsed.AbsoluteUri + "/");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(Subdomain)} or {SectionName}:{nameof(BaseUrl)} must be configured.");
        }

        var host = string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? $"{Subdomain}.ebilling.maxio.com"
            : $"{Subdomain}.chargify.com";

        return new Uri($"https://{host}/");
    }
}