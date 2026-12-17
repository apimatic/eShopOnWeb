using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioProductFamilyResponse
{
    public MaxioProductFamily? ProductFamily { get; set; }
}

public sealed class MaxioProductFamily
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? AccountingCode { get; set; }
    public string? Description { get; set; }
    public bool? Surcharging { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

public sealed class MaxioProductResponse
{
    public MaxioProduct? Product { get; set; }
}

public sealed class MaxioProduct
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public string? AccountingCode { get; set; }
    public bool? RequestCreditCard { get; set; }
    public int? ExpirationInterval { get; set; }
    public string? ExpirationIntervalUnit { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? InitialChargeInCents { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool? Taxable { get; set; }
    public bool? InitialChargeAfterTrial { get; set; }
    public int? VersionNumber { get; set; }
    public MaxioProductFamily? ProductFamily { get; set; }
    public int? DefaultProductPricePointId { get; set; }
    public int? ProductPricePointId { get; set; }
    public string? ProductPricePointName { get; set; }
    public string? ProductPricePointHandle { get; set; }
}

public sealed class MaxioCustomerResponse
{
    public MaxioCustomer? Customer { get; set; }
}

public sealed class MaxioCustomer
{
    public int Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Organization { get; set; }
    public string? Reference { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class MaxioCreateCustomerRequest
{
    public MaxioCreateCustomer Customer { get; set; } = new();
}

public sealed class MaxioCreateCustomer
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public string? Organization { get; set; }
}

public sealed class MaxioSubscriptionResponse
{
    public MaxioSubscription? Subscription { get; set; }
}

public sealed class MaxioSubscription
{
    public int Id { get; set; }
    public string? State { get; set; }
    public long? BalanceInCents { get; set; }
    public long? TotalRevenueInCents { get; set; }
    public long? ProductPriceInCents { get; set; }
    public int? ProductVersionNumber { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? CancellationMessage { get; set; }
    public string? CancellationMethod { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public string? PreviousState { get; set; }
    public int? SignupPaymentId { get; set; }
    public string? SignupRevenue { get; set; }
    public DateTimeOffset? DelayedCancelAt { get; set; }
    public string? CouponCode { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? PaymentType { get; set; }
    public string? Reference { get; set; }
    public string? Currency { get; set; }
    public int? ProductPricePointId { get; set; }
    public string? ProductPricePointType { get; set; }
    public int? CustomerId { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
    public DateTimeOffset? ScheduledCancellationAt { get; set; }
    public DateTimeOffset? AutomaticallyResumeAt { get; set; }
    public DateTimeOffset? OnHoldAt { get; set; }
    public bool? ReceivesInvoiceEmails { get; set; }
    public string? Locale { get; set; }
    public long? CreditBalanceInCents { get; set; }
    public long? PrepaymentBalanceInCents { get; set; }
}

public sealed class MaxioCreateSubscriptionRequest
{
    public MaxioCreateSubscription Subscription { get; set; } = new();
}

public sealed class MaxioCreateSubscription
{
    public string? ProductHandle { get; set; }
    public int? ProductId { get; set; }
    public string? ProductPricePointHandle { get; set; }
    public int? ProductPricePointId { get; set; }
    public int? CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public string? Reference { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? ReceivesInvoiceEmails { get; set; }
    public string? Currency { get; set; }
    public string? CancellationMessage { get; set; }
    public string? CancellationMethod { get; set; }
    public string? ReasonCode { get; set; }
    public string? CouponCode { get; set; }
    public List<string>? CouponCodes { get; set; }
}
