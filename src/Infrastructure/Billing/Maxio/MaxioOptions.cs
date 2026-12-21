using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section. Credential values must be supplied through configuration
/// sources that stay out of the repository (user-secrets, environment variables);
/// nothing in this class may ever be hard-coded.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds to.</summary>
    public const string SectionName = "Maxio";

    /// <summary>
    /// The Maxio API key. Per the Maxio OpenAPI specification it is used as the
    /// username of HTTP Basic authentication; the password is the literal "x".
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The Advanced Billing site subdomain. Used to derive the API base address
    /// (<c>https://{site}.chargify.com</c>, the production server template from the
    /// Maxio OpenAPI specification) when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscribable plans. Handles are
    /// stable across Maxio re-seeds; numeric ids are not.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override. When set, it is used verbatim as the API base address instead
    /// of deriving one from <see cref="Subdomain"/> (e.g. for EU-hosted sites, whose
    /// server template in the spec is different).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional sandbox/demo aid. Some Maxio sites enforce "a payment method must be on
    /// file" when a subscription is created with a balance due at signup. When this value
    /// is set, it is attached at subscription creation as the card's full number via the
    /// spec's credit_card_attributes (Payment-Profile-Attributes) payload, using a
    /// far-future expiry suitable for a sandbox test card (e.g. a gateway test number).
    /// When not set, signups are attempted card-free and any Maxio rejection is surfaced
    /// to the caller unchanged. This value must come from configuration sources that stay
    /// out of the repository (user-secrets / environment variables); nothing here may be
    /// hard-coded.
    /// </summary>
    public string? SignupCardNumber { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// derived from <see cref="Subdomain"/> using the server template from the Maxio
    /// OpenAPI specification (<c>https://{site}.chargify.com</c>).
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when neither value is usable.</exception>
    public Uri ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException(
                    $"Maxio configuration is invalid: '{MaxioOptions.SectionName}:BaseUrl' must be an absolute http(s) address.");
            }

            return uri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio configuration is incomplete: set either '{MaxioOptions.SectionName}:BaseUrl' or '{MaxioOptions.SectionName}:Subdomain'.");
        }

        return new Uri($"https://{Subdomain.Trim()}.chargify.com");
    }
}