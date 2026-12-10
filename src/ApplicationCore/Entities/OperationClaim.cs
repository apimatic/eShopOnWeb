using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public enum OperationClaimState
{
    /// <summary>The claimant is calling the provider.</summary>
    InProgress = 0,

    /// <summary>The provider call finished and its result was recorded.</summary>
    Completed = 1,

    /// <summary>The provider may have acted but the result could not be read; the next request replays it.</summary>
    Unknown = 2,
}

/// <summary>
/// A durable claim on one money-moving operation (authorize an order, capture it, refund it under a key, ...).
/// The claim's <see cref="Key"/> is the primary key, so the store itself refuses a second claim for the same
/// operation — that refusal, made before the provider is called, is what stops a double-click from authorizing,
/// capturing or refunding twice. The claim also keeps the provider idempotency key used for the call so a replay
/// after an unknown outcome reuses it.
/// </summary>
public class OperationClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private OperationClaim() { }

    public OperationClaim(string key, string scope, string operation, string requestId, decimal? amount,
        DateTimeOffset now)
    {
        Key = key;
        Scope = scope;
        Operation = operation;
        RequestId = requestId;
        Amount = amount;
        State = OperationClaimState.InProgress;
        CreatedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public string Key { get; private set; }

    /// <summary>Groups claims that share a ledger (e.g. every refund of one order).</summary>
    public string Scope { get; private set; }

    public string Operation { get; private set; }

    /// <summary>Provider idempotency key for this operation; reused verbatim on any replay.</summary>
    public string RequestId { get; private set; }

    public decimal? Amount { get; private set; }

    public OperationClaimState State { get; private set; }

    /// <summary>Id of what the operation produced (e.g. the refund id), once completed.</summary>
    public string? ResultReference { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic-concurrency token: only one request can take over an unknown/abandoned claim.</summary>
    public Guid Version { get; private set; }

    public void Complete(string? resultReference, DateTimeOffset now)
    {
        State = OperationClaimState.Completed;
        ResultReference = resultReference;
        Touch(now);
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        State = OperationClaimState.Unknown;
        Touch(now);
    }

    public void Resume(DateTimeOffset now)
    {
        State = OperationClaimState.InProgress;
        Touch(now);
    }

    /// <summary>
    /// An in-progress claim older than <paramref name="abandonAfter"/> belongs to a request that died before
    /// recording its result; it is treated like an unknown outcome.
    /// </summary>
    public bool CanBeTakenOver(DateTimeOffset now, TimeSpan abandonAfter) =>
        State == OperationClaimState.Unknown ||
        (State == OperationClaimState.InProgress && now - UpdatedAt > abandonAfter);

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
