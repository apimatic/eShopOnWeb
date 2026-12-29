using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The eShopOnWeb user as the billing system knows them.</summary>
/// <param name="Reference">Stable eShop user id - the Maxio customer reference (idempotency key).</param>
public record MaxioUser(string Reference, string Email, string FirstName, string LastName);

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool IsPartial);

public record SubscriptionDto(
    int Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

/// <summary>A failure already translated into a caller-safe status and message.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode Status { get; }
}
