using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace PublicApiIntegrationTests.Payments;

public sealed class FakePayPalGateway : IPayPalGateway
{
    private int _counter;

    public int CreateOrderCalls { get; private set; }
    public int AuthorizeCalls { get; private set; }
    public int GetAuthorizationCalls { get; private set; }
    public int CaptureCalls { get; private set; }
    public int ReauthorizeCalls { get; private set; }
    public int VoidCalls { get; private set; }
    public int RefundCalls { get; private set; }
    public int TokenCalls { get; private set; }
    public int DeleteTokenCalls { get; private set; }
    public int SearchCalls { get; private set; }

    public decimal? LastAuthorizeAmount { get; private set; }
    public string? LastVaultTokenId { get; private set; }
    public List<string?> AuthorizeVaultTokens { get; } = new();
    public decimal? LastCaptureAmount { get; private set; }
    public string? LastCustomerId { get; private set; }
    public string? LastSavedCardLast4 { get; private set; }
    public List<string> DeletedTokens { get; } = new();
    public List<PayPalRefundResult> Refunds { get; } = new();
    public List<PayPalCaptureResult> Captures { get; } = new();
    public List<PayPalPaymentTokenResult> Tokens { get; } = new();
    public DateTimeOffset? LastSearchFrom { get; private set; }
    public DateTimeOffset? LastSearchTo { get; private set; }

    public DateTimeOffset AuthorizationExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddDays(3);
    public string AuthorizationStatus { get; set; } = "CREATED";
    public PayPalGatewayException? ReauthorizeException { get; set; }
    public PayPalTransactionSearchResult SearchResult { get; set; } = new([], 0, 0, 0, false, null);

    public Task<PayPalOrderCreatedResult> CreateOrderAsync(
        decimal amount,
        string currency,
        string description,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        CreateOrderCalls++;
        return Task.FromResult(new PayPalOrderCreatedResult($"PPO-{++_counter}", "CREATED", false));
    }

    public Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardDetails? card,
        string? vaultTokenId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        AuthorizeCalls++;
        LastAuthorizeAmount = amount;
        LastVaultTokenId = vaultTokenId;
        AuthorizeVaultTokens.Add(vaultTokenId);
        AuthorizationStatus = "CREATED";
        return Task.FromResult(new PayPalAuthorizationResult(
            payPalOrderId,
            $"AUTH-{++_counter}",
            AuthorizationStatus,
            AuthorizationExpiresAt,
            amount,
            currency,
            false));
    }

    public Task<PayPalOrderSnapshot> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        return Task.FromResult(new PayPalOrderSnapshot(
            payPalOrderId,
            "COMPLETED",
            Array.Empty<PayPalAuthorizationSnapshot>(),
            Captures.Select(c => new PayPalCaptureSnapshot(c.CaptureId, c.Status, c.Amount, c.Currency, c.PayPalFee, c.NetAmount, null, null)).ToList(),
            Refunds.Select(r => new PayPalRefundSnapshot(r.RefundId, r.Status, r.Amount, r.Currency, null, null)).ToList()));
    }

    public Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        GetAuthorizationCalls++;
        return Task.FromResult(new PayPalAuthorizationResult(
            null,
            authorizationId,
            AuthorizationStatus,
            AuthorizationExpiresAt,
            null,
            null,
            false));
    }

    public Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string payPalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken)
    {
        CaptureCalls++;
        LastCaptureAmount = amount;
        var result = new PayPalCaptureResult($"CAP-{++_counter}", "COMPLETED", amount, currency, 0.80m, amount - 0.80m);
        Captures.Add(result);
        return Task.FromResult(result);
    }

    public Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken)
    {
        ReauthorizeCalls++;
        if (ReauthorizeException is not null)
        {
            throw ReauthorizeException;
        }

        AuthorizationStatus = "CREATED";
        AuthorizationExpiresAt = DateTimeOffset.UtcNow.AddDays(3);
        return Task.FromResult(new PayPalAuthorizationResult(
            null,
            $"AUTH-{++_counter}",
            AuthorizationStatus,
            AuthorizationExpiresAt,
            amount,
            currency,
            false));
    }

    public Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken)
    {
        VoidCalls++;
        AuthorizationStatus = "VOIDED";
        return Task.FromResult(new PayPalAuthorizationResult(null, authorizationId, "VOIDED", null, null, null, false));
    }

    public Task<PayPalRefundResult> RefundCaptureAsync(
        string payPalOrderId,
        string captureId,
        decimal amount,
        string currency,
        string customId,
        string requestId,
        CancellationToken cancellationToken)
    {
        RefundCalls++;
        var result = new PayPalRefundResult($"REF-{++_counter}", "COMPLETED", amount, currency, 0.10m, amount - 0.10m, null);
        Refunds.Add(result);
        return Task.FromResult(result);
    }

    public Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string customerId,
        string requestId,
        CancellationToken cancellationToken)
    {
        TokenCalls++;
        LastCustomerId = customerId;
        LastSavedCardLast4 = card.Number[^4..];
        var result = new PayPalPaymentTokenResult($"TOK-{++_counter}", card.Number[^4..], "VISA", card.Expiry, card.Name);
        Tokens.Add(result);
        return Task.FromResult(result);
    }

    public Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken)
    {
        DeleteTokenCalls++;
        DeletedTokens.Add(tokenId);
        return Task.CompletedTask;
    }

    public Task<PayPalTransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        SearchCalls++;
        LastSearchFrom = from;
        LastSearchTo = to;
        return Task.FromResult(SearchResult);
    }
}
