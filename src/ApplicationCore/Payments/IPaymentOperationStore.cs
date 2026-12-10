using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public enum ClaimOutcome
{
    /// <summary>This request now owns the action (a new claim was stored).</summary>
    Acquired,

    /// <summary>An earlier attempt ended with an unknown outcome (or was abandoned); this request resumes it with the stored provider keys.</summary>
    Resumed,

    /// <summary>The action already completed; nothing must be sent again.</summary>
    AlreadySucceeded,

    /// <summary>Another request is performing the action right now.</summary>
    InProgress,
}

public sealed record ClaimResult(ClaimOutcome Outcome, PaymentOperation Operation);

/// <summary>
/// Durable claims on money-moving actions, stored where the application keeps its orders. A claim is an
/// insert keyed by the action; the store refuses a second insert of the same key, which is what stops a
/// double-click from reaching the provider twice.
/// </summary>
public interface IPaymentOperationStore
{
    /// <param name="staleAfter">An in-progress claim older than this is treated as abandoned and resumed.</param>
    Task<ClaimResult> ClaimAsync(PaymentOperation candidate, TimeSpan staleAfter, CancellationToken cancellationToken);

    Task SaveAsync(PaymentOperation operation, CancellationToken cancellationToken);

    /// <summary>Drop the claim (the provider refused the action, so it may be tried again).</summary>
    Task ReleaseAsync(PaymentOperation operation, CancellationToken cancellationToken);
}
