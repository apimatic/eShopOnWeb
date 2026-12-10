#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

/// <summary>In-memory stand-in for PayPal that counts every write the application sends.</summary>
public sealed class FakePaymentGateway : IPaymentGateway
{
    private int _seq;
    public string Currency => "USD";

    public TimeSpan AuthorizeDelay { get; set; } = TimeSpan.Zero;
    public DateTimeOffset AuthorizationCreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string AuthorizationStatus { get; set; } = "CREATED";
    public Exception? ReauthorizeFailure { get; set; }
    public Exception? NextCaptureFailure { get; set; }
    public CaptureResult? CaptureVisibleOnOrder { get; set; }

    public ConcurrentQueue<AuthorizePaymentCommand> Authorizations { get; } = new();
    public ConcurrentQueue<string> Captures { get; } = new();
    public ConcurrentQueue<string> Reauthorizations { get; } = new();
    public ConcurrentQueue<string> Voids { get; } = new();
    public ConcurrentQueue<(string RequestId, decimal Amount)> Refunds { get; } = new();
    public ConcurrentQueue<string> VaultDeletes { get; } = new();

    private string Next(string prefix) => $"{prefix}{Interlocked.Increment(ref _seq)}";

    public async Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken)
    {
        Authorizations.Enqueue(command);
        if (AuthorizeDelay > TimeSpan.Zero) await Task.Delay(AuthorizeDelay, cancellationToken);
        return new AuthorizationResult(AuthorizationOutcome.Authorized, Next("ORDER"), Next("AUTH"), "CREATED", command.Amount, command.Currency,
            AuthorizationCreatedAt, AuthorizationCreatedAt.AddDays(29), "VISA", "1111", null);
    }

    public Task<AuthorizationResult> FindAuthorizationAsync(string providerOrderId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<AuthorizationSnapshot> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken) =>
        Task.FromResult(new AuthorizationSnapshot(authorizationId, AuthorizationStatus, null, AuthorizationCreatedAt, AuthorizationCreatedAt.AddDays(29)));

    public Task<AuthorizationSnapshot> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken)
    {
        Reauthorizations.Enqueue(authorizationId);
        if (ReauthorizeFailure is not null) throw ReauthorizeFailure;
        AuthorizationCreatedAt = DateTimeOffset.UtcNow.AddDays(10); // the renewed hold is fresh relative to the test clock
        return Task.FromResult(new AuthorizationSnapshot(Next("AUTH"), "CREATED", amount, AuthorizationCreatedAt, AuthorizationCreatedAt.AddDays(29)));
    }

    public Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId, string requestId,
        string? providerOrderId, CancellationToken cancellationToken)
    {
        Captures.Enqueue(authorizationId);
        if (NextCaptureFailure is { } failure)
        {
            NextCaptureFailure = null;
            throw failure;
        }
        return Task.FromResult(new CaptureResult(Next("CAP"), "COMPLETED", amount, currency, 1.81m, amount - 1.81m));
    }

    public Task<CaptureResult?> FindCaptureAsync(string providerOrderId, CancellationToken cancellationToken) =>
        Task.FromResult(CaptureVisibleOnOrder);

    public Task<AuthorizationSnapshot> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        Voids.Enqueue(authorizationId);
        return Task.FromResult(new AuthorizationSnapshot(authorizationId, "VOIDED", null, null, null));
    }

    public Task<RefundResult> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId,
        string? providerOrderId, CancellationToken cancellationToken)
    {
        Refunds.Enqueue((requestId, amount));
        return Task.FromResult(new RefundResult(Next("REF"), "COMPLETED", amount));
    }

    public Task<VaultedCard> VaultCardAsync(CardDetails card, string? customerId, string requestId, CancellationToken cancellationToken) =>
        Task.FromResult(new VaultedCard(Next("TOKEN"), customerId ?? "CUST1", "VISA", card.LastDigits, card.Expiry));

    public Task<VaultedCard?> FindVaultedCardAsync(string customerId, string lastDigits, string expiry, IReadOnlySet<string> knownTokenIds,
        CancellationToken cancellationToken) => Task.FromResult<VaultedCard?>(null);

    public Task DeleteVaultedCardAsync(string tokenId, CancellationToken cancellationToken)
    {
        VaultDeletes.Enqueue(tokenId);
        return Task.CompletedTask;
    }

    public Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        Task.FromResult(new TransactionSearchResult(Array.Empty<ProviderTransaction>(), true, null, 1, null));

    public static PaymentProviderException Rejected(string message) =>
        new(message, PaymentProviderFailure.Rejected, 422, "UNPROCESSABLE_ENTITY", "dbg-test");

    public static PaymentProviderException Unknown() =>
        new("unknown outcome", PaymentProviderFailure.OutcomeUnknown);
}
