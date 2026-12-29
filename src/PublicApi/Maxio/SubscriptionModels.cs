using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string? Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool IsComplete);

/// <summary>Result of a write: the subscription and whether this call changed anything (false = repeat matched).</summary>
public record SubscriptionOutcome(SubscriptionDto Subscription, bool Changed);

/// <summary>
/// The one failure type the billing gateway raises. Carries a caller-safe message and the HTTP status to answer with.
/// Never carries provider or SDK exception text.
/// </summary>
public class MaxioGatewayException : Exception
{
    public HttpStatusCode Status { get; }
    /// <summary>True when a write may or may not have reached Maxio (timeout / dropped connection).</summary>
    public bool OutcomeUnknown { get; }

    public MaxioGatewayException(HttpStatusCode status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }
}
