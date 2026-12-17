using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record MaxioPlan(
    int Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

public sealed record MaxioCustomer(
    int Id,
    string? Reference,
    string? FirstName,
    string? LastName,
    string? Email);

public sealed record MaxioSubscription(
    int Id,
    string? Reference,
    string? State,
    string? PaymentCollectionMethod,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    int? CustomerId,
    string? ProductHandle,
    string? ProductName,
    string? Currency);

public sealed record MaxioCreateCustomerRequest(
    string FirstName,
    string LastName,
    string Email,
    string Reference,
    string? Organization = null);

public sealed record MaxioCreateSubscriptionRequest(
    int CustomerId,
    string ProductHandle,
    string Reference,
    string PaymentCollectionMethod = "remittance");

public sealed record SubscriptionUser(
    string Id,
    string Email);

public sealed record SubscribeResult(
    MaxioCustomer Customer,
    MaxioSubscription Subscription,
    bool Created);

public sealed record CustomerSubscriptionsResult(
    MaxioCustomer? Customer,
    IReadOnlyList<MaxioSubscription> Subscriptions);
