using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Options bound from the "Maxio:" configuration section (e.g. .NET user-secrets,
/// environment variables, or appsettings). No values from this section may be
/// hard-coded or committed to the repository.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds to.</summary>
    public const string ConfigurationSectionName = "Maxio";

    /// <summary>
    /// Maxio (Chargify) Billing API key. Used as the username for HTTP Basic
    /// authentication (the password is the literal "X", per Maxio docs).
    /// Bound from <c>Maxio:ApiKey</c>.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (e.g. the sandbox site subdomain). Used to derive the
    /// Billing API base address when <see cref="BaseUrl"/> is not set.
    /// Bound from <c>Maxio:Subdomain</c>.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscribable plans.
    /// Bound from <c>Maxio:ProductFamilyHandle</c>.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of
    /// deriving one from <see cref="Subdomain"/>. Bound from <c>Maxio:BaseUrl</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional override for the payment collection method used when creating
    /// subscriptions. Bound from <c>Maxio:PaymentCollectionMethod</c>.
    /// </summary>
    /// <remarks>
    /// The eShopOnWeb subscribe flow never captures card details, so the default is
    /// <see cref="DefaultPaymentCollectionMethod"/> ("remittance"): per the Billing API,
    /// a subscription on a paid product requires a payment method unless collection is
    /// remittance/invoice-based (an invoice is generated instead of charging a card).
    /// </remarks>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Payment collection method used when <see cref="PaymentCollectionMethod"/> is not set.</summary>
    public const string DefaultPaymentCollectionMethod = "remittance";

    private static readonly HashSet<string> KnownPaymentCollectionMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "automatic", "remittance", "prepaid", "invoice"
    };

    /// <summary>
    /// Resolves the effective payment collection method for subscription signups.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">Thrown when an unknown method is configured.</exception>
    public string ResolvePaymentCollectionMethod()
    {
        if (string.IsNullOrWhiteSpace(PaymentCollectionMethod))
        {
            return DefaultPaymentCollectionMethod;
        }

        var method = PaymentCollectionMethod.Trim();
        if (!KnownPaymentCollectionMethods.Contains(method))
        {
            throw new MaxioConfigurationException(
                $"Maxio:PaymentCollectionMethod '{method}' is not a valid Billing API payment collection method " +
                "(valid: automatic, remittance, prepaid, invoice).");
        }

        return method;
    }

    /// <summary>
    /// Resolves the effective Billing API base address.
    /// Per the Maxio Billing API docs, US-environment sites are hosted at
    /// <c>https://{subdomain}.chargify.com</c>; other hosting environments or an
    /// API Gateway connector can be targeted by setting <see cref="BaseUrl"/>.
    /// </summary>
    /// <exception cref="MaxioConfigurationException">Thrown when neither <see cref="BaseUrl"/> nor <see cref="Subdomain"/> is configured.</exception>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute http(s) URL.");
            }

            return uri;
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return new Uri($"https://{Subdomain.Trim()}.chargify.com");
        }

        throw new MaxioConfigurationException(
            "Maxio is not configured: set Maxio:Subdomain (to derive https://{subdomain}.chargify.com) or Maxio:BaseUrl.");
    }
}