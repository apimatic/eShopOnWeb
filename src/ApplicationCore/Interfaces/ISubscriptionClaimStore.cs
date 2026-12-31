using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <param name="PreviousReference">The subscription reference the previous holder last used, if any.</param>
/// <param name="OutcomeUnknownSince">Set when an earlier write has not been settled yet.</param>
public record SubscriptionClaimAttempt(
    string CustomerReference,
    Guid AttemptId,
    string? PreviousReference,
    DateTimeOffset? OutcomeUnknownSince);

/// <summary>
/// Durable, exclusive claims that stop two requests from writing to the billing system for the same
/// shopper at the same time.
/// </summary>
public interface ISubscriptionClaimStore
{
    /// <returns>The claim, or null while another request holds it.</returns>
    Task<SubscriptionClaimAttempt?> TryClaimAsync(string customerReference, CancellationToken cancellationToken);

    /// <summary>Records the reference about to be sent.</summary>
    /// <returns>False when the claim was lost, in which case nothing may be sent.</returns>
    Task<bool> RecordReferenceAsync(SubscriptionClaimAttempt attempt, string subscriptionReference,
        CancellationToken cancellationToken);

    Task CompleteAsync(SubscriptionClaimAttempt attempt, int customerId, int subscriptionId, string? subscriptionReference);

    Task MarkOutcomeUnknownAsync(SubscriptionClaimAttempt attempt, DateTimeOffset since);

    Task ReleaseAsync(SubscriptionClaimAttempt attempt);
}
