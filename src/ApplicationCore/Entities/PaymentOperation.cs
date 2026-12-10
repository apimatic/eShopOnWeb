using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public enum PaymentOperationState
{
    /// <summary>Claimed; the provider call is in flight.</summary>
    InProgress = 0,

    /// <summary>The provider may or may not have acted (connection lost after sending); resumed by repeating the request.</summary>
    Unknown = 1,

    /// <summary>The provider call finished and its result is recorded.</summary>
    Succeeded = 2,
}

/// <summary>
/// A claim on one money-moving action (pay an order, settle it, one refund, ...). Its primary key is the
/// action's deterministic key, so a second request for the same action is refused by the store before it
/// reaches the provider. It also keeps the provider idempotency keys (PayPal-Request-Id) so a resumed
/// action re-sends exactly the same request.
/// </summary>
public class PaymentOperation : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentOperation() { }

    public PaymentOperation(string key, string kind, string providerRequestId, string? secondaryProviderRequestId, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(key, nameof(key));
        Guard.Against.NullOrWhiteSpace(kind, nameof(kind));
        Guard.Against.NullOrWhiteSpace(providerRequestId, nameof(providerRequestId));
        Key = key;
        Kind = kind;
        ProviderRequestId = providerRequestId;
        SecondaryProviderRequestId = secondaryProviderRequestId;
        State = PaymentOperationState.InProgress;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public string Key { get; private set; }
    public string Kind { get; private set; }
    public PaymentOperationState State { get; private set; }

    /// <summary>PayPal-Request-Id for the (first) provider write this action makes.</summary>
    public string ProviderRequestId { get; private set; }

    /// <summary>PayPal-Request-Id for a second provider write in the same action (e.g. authorize after create, reauthorize before capture).</summary>
    public string? SecondaryProviderRequestId { get; private set; }

    /// <summary>A reference fixed at claim time (e.g. the invoice id sent to PayPal).</summary>
    public string? Reference { get; private set; }

    /// <summary>The amount the action was requested for, when it has one (refunds).</summary>
    public decimal? Amount { get; private set; }

    /// <summary>The provider id produced by the action (e.g. the refund id), once known.</summary>
    public string? ResultReference { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public PaymentOperation WithReference(string? reference)
    {
        Reference = reference;
        return this;
    }

    public PaymentOperation WithAmount(decimal? amount)
    {
        Amount = amount;
        return this;
    }

    public void MarkSucceeded(string? resultReference, DateTimeOffset now)
    {
        State = PaymentOperationState.Succeeded;
        ResultReference = resultReference ?? ResultReference;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        State = PaymentOperationState.Unknown;
        UpdatedAt = now;
    }

    public void MarkResumed(DateTimeOffset now)
    {
        State = PaymentOperationState.InProgress;
        UpdatedAt = now;
    }
}
