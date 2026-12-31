using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool Test, bool? RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(string Handle, string Name, string? Description, long PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard,
    MaxioProductFamily ProductFamily);
internal sealed record MaxioProductFamily(string Handle);

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string Reference);
internal sealed record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);
internal sealed record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, string Reference, MaxioCustomer Customer, MaxioProduct? Product);
internal sealed record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);
internal sealed record MaxioCreateSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod, string? ReceivesInvoiceEmails);
