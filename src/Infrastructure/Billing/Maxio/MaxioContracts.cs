using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The parts of the Maxio Advanced Billing API contract this integration uses (snake_case on the wire).
// See https://developers.maxio.com/http/advanced-billing-api/api-endpoints

internal record MaxioSiteResponse(MaxioSite Site);

internal record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal record MaxioProductResponse(MaxioProduct Product);

internal record MaxioProduct(
    string? Name,
    string? Handle,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record MaxioCustomerResponse(MaxioCustomer Customer);

internal record MaxioCustomer(long Id);

internal record MaxioCreateCustomerRequest(MaxioCreateCustomer Customer);

internal record MaxioCreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record MaxioSubscriptionResponse(MaxioSubscription Subscription);

internal record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    string? Currency,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    MaxioProduct? Product);

internal record MaxioCreateSubscriptionRequest(MaxioCreateSubscription Subscription);

internal record MaxioCreateSubscription(long CustomerId, string ProductHandle, string PaymentCollectionMethod, string Reference);

internal record MaxioErrorResponse(List<string>? Errors);
