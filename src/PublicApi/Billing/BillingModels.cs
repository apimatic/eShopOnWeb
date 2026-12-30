using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriberIdentity(string UserId, string Email);

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public record PlanCatalog(IReadOnlyList<PlanDto> Plans, bool Truncated);

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public record SubscribeResult(SubscriptionDto Subscription, bool Created);

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public class BillingException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public BillingException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
        => StatusCode = status;
}
