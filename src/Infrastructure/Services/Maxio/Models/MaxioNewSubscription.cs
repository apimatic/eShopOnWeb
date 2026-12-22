namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// Request body model for POST /subscriptions.json (spec: components/schemas/Create-Subscription.yaml).
/// Serialized as { "subscription": { ... } } with snake_case property names.
/// A subscription is identified by an existing customer (customer_id) and a product (product_handle).
/// </summary>
public class MaxioNewSubscription
{
    public long? CustomerId { get; set; }

    public string? ProductHandle { get; set; }

    /// <summary>Spec Collection-Method enum: automatic | remittance | prepaid | invoice.</summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Optional app-supplied reference for the subscription itself.</summary>
    public string? Reference { get; set; }
}