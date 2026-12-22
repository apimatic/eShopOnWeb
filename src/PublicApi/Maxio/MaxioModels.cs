using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Wire types for the Maxio Advanced Billing REST API.
// Shapes verified against the live Maxio sandbox API (see src/PublicApi/Maxio/README.md).

#region Responses

public class MaxioProductFamilyEnvelope
{
    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; init; }
}

public class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("archived_at")]
    public string? ArchivedAt { get; init; }
}

public class MaxioProductEnvelope
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; init; }
}

/// <summary>
/// A Maxio product. In this app's catalog, products within the configured product
/// family act as the subscription plans.
/// </summary>
public class MaxioProduct
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("price_in_cents")]
    public int PriceInCents { get; init; }

    [JsonPropertyName("interval")]
    public int Interval { get; init; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; init; }

    [JsonPropertyName("trial_type")]
    public string? TrialType { get; init; }

    [JsonPropertyName("initial_charge_in_cents")]
    public int? InitialChargeInCents { get; init; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; init; }

    [JsonPropertyName("request_credit_card")]
    public bool RequestCreditCard { get; init; }

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; init; }

    [JsonPropertyName("archived_at")]
    public string? ArchivedAt { get; init; }
}

public class MaxioCustomerEnvelope
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; init; }
}

public class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; init; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; init; }

    [JsonPropertyName("email")]
    public string? Email { get; init; }

    [JsonPropertyName("organization")]
    public string? Organization { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; init; }
}

public class MaxioSubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; init; }
}

public class MaxioSubscription
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }

    [JsonPropertyName("product_price_in_cents")]
    public int ProductPriceInCents { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("payment_collection_method")]
    public string? PaymentCollectionMethod { get; init; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; init; }

    [JsonPropertyName("activated_at")]
    public string? ActivatedAt { get; init; }

    [JsonPropertyName("canceled_at")]
    public string? CanceledAt { get; init; }

    [JsonPropertyName("current_period_started_at")]
    public string? CurrentPeriodStartedAt { get; init; }

    [JsonPropertyName("current_period_ends_at")]
    public string? CurrentPeriodEndsAt { get; init; }

    [JsonPropertyName("next_assessment_at")]
    public string? NextAssessmentAt { get; init; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; init; }
}

#endregion

#region Requests

public class MaxioCreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public MaxioCustomerPayload Customer { get; }

    public MaxioCreateCustomerRequest(string reference, string? firstName, string? lastName, string? email, string? organization)
    {
        Customer = new MaxioCustomerPayload(reference, firstName, lastName, email, organization);
    }

    public class MaxioCustomerPayload
    {
        [JsonPropertyName("reference")]
        public string Reference { get; }

        [JsonPropertyName("first_name")]
        public string? FirstName { get; }

        [JsonPropertyName("last_name")]
        public string? LastName { get; }

        [JsonPropertyName("email")]
        public string? Email { get; }

        [JsonPropertyName("organization")]
        public string? Organization { get; }

        public MaxioCustomerPayload(string reference, string? firstName, string? lastName, string? email, string? organization)
        {
            Reference = reference;
            FirstName = firstName;
            LastName = lastName;
            Email = email;
            Organization = organization;
        }
    }

    // Parameterless constructor is required by System.Text.Json for (de)serialization.
    public MaxioCreateCustomerRequest() : this(string.Empty, null, null, null, null)
    {
    }
}

public class MaxioCreateSubscriptionRequest
{
    [JsonPropertyName("subscription")]
    public MaxioSubscriptionPayload Subscription { get; }

    public MaxioCreateSubscriptionRequest(string customerReference, string productHandle, string paymentCollectionMethod)
    {
        Subscription = new MaxioSubscriptionPayload(customerReference, productHandle, paymentCollectionMethod);
    }

    public class MaxioSubscriptionPayload
    {
        [JsonPropertyName("customer_reference")]
        public string CustomerReference { get; }

        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; }

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; }

        public MaxioSubscriptionPayload(string customerReference, string productHandle, string paymentCollectionMethod)
        {
            CustomerReference = customerReference;
            ProductHandle = productHandle;
            PaymentCollectionMethod = paymentCollectionMethod;
        }
    }

    // Parameterless constructor is required by System.Text.Json for (de)serialization.
    public MaxioCreateSubscriptionRequest() : this(string.Empty, string.Empty, string.Empty)
    {
    }
}

#endregion

