using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Billing API wire format that the shop uses. Property names are converted to and
// from snake_case by the serializer options in MaxioBillingGateway.

internal sealed record MaxioSiteEnvelope(MaxioSite? Site);

internal sealed record MaxioSite(string? Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductEnvelope(MaxioProduct? Product);

internal sealed record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

internal sealed record MaxioProductFamily(string? Handle);

internal sealed record MaxioCustomerEnvelope(MaxioCustomer? Customer);

internal sealed record MaxioCustomer(long Id);

internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription? Subscription);

internal sealed record MaxioSubscription(
    long Id,
    string? Reference,
    string? State,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset CreatedAt,
    MaxioCustomer? Customer,
    MaxioProduct? Product);

internal sealed record MaxioCreateCustomerRequest(MaxioNewCustomer Customer, string UniquenessToken);

internal sealed record MaxioNewCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioCreateSubscriptionRequest(MaxioNewSubscription Subscription, string UniquenessToken);

internal sealed record MaxioNewSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
