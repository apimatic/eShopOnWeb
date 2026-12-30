using System;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas. Keep provider envelopes and
// customer details internal. MaxioClient maps property names to snake_case.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval,
    string IntervalUnit, ProductFamily ProductFamily, DateTimeOffset? ArchivedAt,
    bool RequireCreditCard, bool RequireBillingAddress, bool RequireShippingAddress)
{
    internal SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? PriceInCents;
        if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null ||
            Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit) || string.IsNullOrWhiteSpace(currency))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
    }
}

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);
internal record CreateCustomerRequest(CreateCustomer Customer);
internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, Customer Customer, Product? Product);
internal record CreateSubscriptionRequest(CreateSubscription Subscription);
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference, string PaymentCollectionMethod);

// Customer-Error-Response allows either a customer object or a list of strings.
// Error-List-Response on subscription creation uses the list form.
internal record ErrorResponse(JsonElement Errors);
