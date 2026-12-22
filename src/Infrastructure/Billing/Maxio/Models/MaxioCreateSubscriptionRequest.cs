using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

/// <summary>
/// Request body for POST /subscriptions.json.
/// Mirrors the "Create Subscription Request" schema in the Maxio OpenAPI
/// specification: the product is identified by product_handle (stable across
/// re-seeds) and an existing customer by customer_id.
/// </summary>
public class MaxioCreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public MaxioCreateSubscription Subscription { get; set; } = new();
}

public class MaxioCreateSubscription
{
    /// <summary>The API handle of the product (plan) to subscribe to.</summary>
    [JsonPropertyName("product_handle")]
    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>
    /// The Maxio id of an existing customer. The spec allows customer_id,
    /// customer_reference or customer_attributes; this integration always
    /// provisions the customer first and passes its id.
    /// </summary>
    [JsonPropertyName("customer_id")]
    public long CustomerId { get; set; }

    /// <summary>
    /// Payment collection method. The eShopOnWeb plans do not require a payment
    /// method, so subscriptions are created with "remittance" (invoices are
    /// issued but no automatic payment is attempted), matching the spec's
    /// card-less signup example.
    /// </summary>
    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; set; }
}