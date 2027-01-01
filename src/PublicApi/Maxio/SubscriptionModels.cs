using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure already translated to an HTTP status and a caller-safe message.</summary>
public sealed class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public sealed record PlanView(string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, bool RequiresPaymentMethod);

public sealed record PlanListing(IReadOnlyList<PlanView> Plans, bool Truncated);

public sealed record SubscriptionView(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public interface ISubscriberContacts
{
    /// <summary>E-mail for the user name, or null when none is known.</summary>
    System.Threading.Tasks.Task<string?> GetEmailAsync(string userName, System.Threading.CancellationToken ct);
}

public interface ISubscriptionService
{
    Task<PlanListing> ListPlansAsync(CancellationToken requestAborted);
    Task<SubscriptionView> SubscribeAsync(string userName, string planHandle);
    Task<IReadOnlyList<SubscriptionView>> ListMineAsync(string userName, CancellationToken requestAborted);
    Task<SubscriptionView> SwitchAsync(string userName, int subscriptionId, string planHandle);
    Task<SubscriptionView> CancelAsync(string userName, int subscriptionId);
}
