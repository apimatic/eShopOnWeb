using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The only failure type that leaves the subscription service. Its message is caller-safe:
/// provider payloads, URLs and SDK type names never reach the HTTP response.
/// </summary>
public enum MaxioFailureKind
{
    ProviderRejected,
    Timeout,
    Transport,
    UnreadableResponse,
    Authentication,
    ReconciliationRequired
}

public sealed class MaxioSubscriptionException : Exception
{
    public int ResponseStatus { get; }
    public MaxioFailureKind FailureKind { get; }

    public MaxioSubscriptionException(
        int responseStatus,
        string message,
        MaxioFailureKind failureKind = MaxioFailureKind.ProviderRejected,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ResponseStatus = responseStatus;
        FailureKind = failureKind;
    }
}

public interface IMaxioSubscriptionService
{
    Task<SubscriptionPlanList> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken);

    Task<SubscriptionDto> SubscribeAsync(
        string userId,
        string userEmail,
        string planHandle,
        Guid correlationId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userId,
        Guid correlationId,
        CancellationToken cancellationToken);
}
