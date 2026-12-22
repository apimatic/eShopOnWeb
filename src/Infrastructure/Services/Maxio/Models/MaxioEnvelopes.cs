namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

// The Maxio API wraps single resources in a one-key envelope and returns
// collections as arrays of single-key wrapper objects. These wrappers model
// those shapes so the client can deserialize with plain System.Text.Json.

internal class MaxioProductFamilyEnvelope
{
    public MaxioProductFamily ProductFamily { get; set; } = new();
}

internal class MaxioProductEnvelope
{
    public MaxioProduct Product { get; set; } = new();
}

internal class MaxioCustomerEnvelope
{
    public MaxioCustomer Customer { get; set; } = new();
}

internal class MaxioSubscriptionEnvelope
{
    public MaxioSubscription Subscription { get; set; } = new();
}

internal class MaxioCustomerRequestEnvelope
{
    public MaxioCustomerRequestEnvelope(MaxioCustomerRequest customer)
    {
        Customer = customer;
    }

    public MaxioCustomerRequest Customer { get; }
}

internal class MaxioSubscriptionRequestEnvelope
{
    public MaxioSubscriptionRequestEnvelope(MaxioSubscriptionRequest subscription)
    {
        Subscription = subscription;
    }

    public MaxioSubscriptionRequest Subscription { get; }
}