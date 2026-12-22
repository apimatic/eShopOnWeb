namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

// Response envelopes and request bodies, shaped exactly as the spec's schemas require:
//   Customer-Response / Subscription-Response / Product-Response wrap the entity in a single
//   top-level property; Create-Customer-Request wraps "customer"; Create-Subscription-Request
//   wraps "subscription". All serialize/deserialize with a snake_case naming policy.

/// <summary>Wrapper for the spec's Customer-Response schema: { "customer": { ... } }.</summary>
public class MaxioCustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Wrapper for the spec's Subscription-Response schema: { "subscription": { ... } }.</summary>
public class MaxioSubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Wrapper for the spec's Product-Response schema: { "product": { ... } }.</summary>
public class MaxioProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

/// <summary>Wrapper for the spec's Site-Response schema: { "site": { ... } }.</summary>
public class MaxioSiteEnvelope
{
    public MaxioSite? Site { get; set; }
}

/// <summary>Body for POST /customers.json (spec's Create-Customer-Request schema).</summary>
public class MaxioCustomerCreatePayload
{
    public MaxioCustomerCreatePayload(string firstName, string lastName, string email, string reference)
    {
        Customer = new MaxioCustomerCreateData
        {
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Reference = reference
        };
    }

    public MaxioCustomerCreateData Customer { get; }
}

/// <summary>The "customer" payload of Create-Customer-Request (spec's Create-Customer schema).</summary>
public class MaxioCustomerCreateData
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

/// <summary>Body for POST /subscriptions.json (spec's Create-Subscription-Request schema).</summary>
public class MaxioSubscriptionCreatePayload
{
    public MaxioSubscriptionCreatePayload(string productHandle, int customerId, string? reference, string? paymentCollectionMethod)
    {
        Subscription = new MaxioSubscriptionCreateData
        {
            ProductHandle = productHandle,
            CustomerId = customerId,
            Reference = reference,
            PaymentCollectionMethod = paymentCollectionMethod
        };
    }

    public MaxioSubscriptionCreateData Subscription { get; }
}

/// <summary>
/// The "subscription" payload of Create-Subscription-Request (spec's Create-Subscription schema).
/// The plan is identified by product_handle; the customer by customer_id; reference is an
/// optional app-provided unique-per-site value used here for idempotency; payment_collection_method
/// selects how the subscription bills (spec's Collection-Method schema).
/// </summary>
public class MaxioSubscriptionCreateData
{
    public string ProductHandle { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public string? Reference { get; set; }
    public string? PaymentCollectionMethod { get; set; }
}