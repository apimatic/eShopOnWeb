using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.ClaimAggregate;

public enum OperationClaimState
{
    InProgress = 0,
    Completed = 1,
    /// <summary>The PayPal call's outcome is unknown; the next caller takes the claim over and replays it.</summary>
    Unknown = 2
}

/// <summary>
/// A claim on a money-moving operation, keyed by a deterministic string (e.g. <c>capture:42</c>). The key
/// is the primary key, so the store itself refuses a second concurrent claim: a double-click or a second
/// instance never reaches PayPal twice.
/// </summary>
public class OperationClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private OperationClaim() { }

    public OperationClaim(string key, DateTimeOffset now)
    {
        Key = key;
        State = OperationClaimState.InProgress;
        CreatedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public string Key { get; private set; }
    public OperationClaimState State { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    /// <summary>Optimistic-concurrency token, so only one caller can take over a stale/unknown claim.</summary>
    public Guid Version { get; private set; }
    /// <summary>What the completed operation produced (e.g. the saved card's id), so a repeat can return it.</summary>
    public string? Reference { get; private set; }

    public void Transition(OperationClaimState state, DateTimeOffset now, string? reference = null)
    {
        Reference = reference ?? Reference;
        State = state;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
