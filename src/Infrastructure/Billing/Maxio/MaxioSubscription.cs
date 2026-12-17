using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed record MaxioSubscription(
    long Id,
    string State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CurrentPeriodStartsAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    int ProductPriceInCents,
    string? PaymentCollectionMethod,
    MaxioProduct? Product,
    MaxioCustomer? Customer);
