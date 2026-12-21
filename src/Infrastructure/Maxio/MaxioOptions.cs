using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration.
/// Bound from the "Maxio" configuration section. No values are hard-coded:
/// the same build can target any Maxio site and any product catalog.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Site API key. Sent as the Basic-auth username (password is "X").</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain, used to derive the API base address
    /// (https://&lt;subdomain&gt;.chargify.com) when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscription plans
    /// offered by eShopOnWeb (e.g. the family seeded for the demo catalog).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional default product (plan) handle used when a subscribe request
    /// does not specify one.
    /// </summary>
    public string? DefaultProductHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim
    /// instead of deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Payment collection method used when the app creates subscriptions
    /// (Maxio create-subscription enum: automatic, remittance, invoice, prepaid).
    /// eShopOnWeb does not capture payment details at subscribe time, so the
    /// default is "invoice" — the subscription is created immediately and
    /// amounts are collected by invoice/remittance rather than by automatic
    /// card charging. Set explicitly (e.g. "automatic") on sites where
    /// subscriptions are created with a payment profile.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Default payment collection method used when none is configured.</summary>
    public const string DefaultPaymentCollectionMethod = "invoice";

    /// <summary>Resolved payment collection method (configured value or the default).</summary>
    public string ResolvePaymentCollectionMethod() =>
        string.IsNullOrWhiteSpace(PaymentCollectionMethod) ? DefaultPaymentCollectionMethod : PaymentCollectionMethod;

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> when set,
    /// otherwise https://&lt;Subdomain&gt;.chargify.com.
    /// </summary>
    public Uri ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(BaseUrl);
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio configuration is incomplete: set '{SectionName}:Subdomain' or '{SectionName}:BaseUrl'.");
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }

    /// <summary>
    /// Validates that the credentials and catalog configuration required to
    /// serve subscription requests are present. Throws <see cref="InvalidOperationException"/> otherwise.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                $"Maxio configuration is incomplete: '{SectionName}:ApiKey' is not set. " +
                "Provide it via user-secrets or environment configuration.");
        }

        ResolveBaseAddress();

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                $"Maxio configuration is incomplete: '{SectionName}:ProductFamilyHandle' is not set.");
        }
    }
}