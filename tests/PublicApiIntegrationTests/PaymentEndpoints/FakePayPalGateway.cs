using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace PublicApiIntegrationTests.PaymentEndpoints;

/// <summary>An in-memory stand-in for PayPal that records what it was asked, honouring request ids as PayPal does.</summary>
public class FakePayPalGateway : IPayPalGateway
{
    public List<string> Calls { get; } = new();
    public Dictionary<string, RefundInfo> Refunds { get; } = new();
    public HashSet<string> Voided { get; } = new();
    public HashSet<string> Deleted { get; } = new();
    public decimal LastAuthorizedAmount;
    private int _n;

    public Task<PayPalOrderInfo> CreateOrderAsync(string requestId, string invoiceId, decimal amount, CancellationToken ct)
    {
        Calls.Add("create");
        LastAuthorizedAmount = amount;
        return Task.FromResult(new PayPalOrderInfo($"PPORDER{++_n}", "CREATED"));
    }

    public Task<AuthorizeResult> AuthorizeOrderAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        Calls.Add(vaultId is null ? "authorize-card" : "authorize-vault");
        var auth = new AuthorizationInfo($"AUTH{++_n}", "CREATED", LastAuthorizedAmount, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(29));
        return Task.FromResult(new AuthorizeResult("COMPLETED", auth, false));
    }

    public Task<AuthorizationInfo?> GetAuthorizationAsync(string id, CancellationToken ct) =>
        Task.FromResult<AuthorizationInfo?>(new AuthorizationInfo(id, Voided.Contains(id) ? "VOIDED" : "CREATED", LastAuthorizedAmount, null, null));
    public Task<AuthorizationInfo?> FindAuthorizationForOrderAsync(string payPalOrderId, CancellationToken ct) => Task.FromResult<AuthorizationInfo?>(null);
    public Task<RefundInfo?> FindRefundByCustomIdAsync(string payPalOrderId, string customId, CancellationToken ct) => Task.FromResult<RefundInfo?>(null);
    public Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string id, decimal amount, CancellationToken ct) =>
        Task.FromResult(new AuthorizationInfo(id, "CREATED", amount, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(29)));

    public Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, string invoiceId, decimal amount, CancellationToken ct)
    {
        Calls.Add("capture");
        return Task.FromResult(new CaptureInfo($"CAP{++_n}", "COMPLETED", amount, 1.50m, amount - 1.50m));
    }

    public Task<CaptureInfo?> FindCaptureForOrderAsync(string payPalOrderId, string invoiceId, CancellationToken ct) => Task.FromResult<CaptureInfo?>(null);
    public Task<CaptureInfo?> GetCaptureAsync(string captureId, CancellationToken ct) => Task.FromResult<CaptureInfo?>(null);

    public Task<AuthorizationInfo> VoidAsync(string requestId, string authorizationId, CancellationToken ct)
    {
        Calls.Add("void");
        Voided.Add(authorizationId);
        return Task.FromResult(new AuthorizationInfo(authorizationId, "VOIDED", null, null, null));
    }

    public Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal? amount, string customId, CancellationToken ct)
    {
        // PayPal replays the original answer for a repeated request id.
        if (Refunds.TryGetValue(requestId, out var done)) return Task.FromResult(done);
        Calls.Add("refund");
        var r = new RefundInfo($"REF{++_n}", "COMPLETED", amount, customId);
        Refunds[requestId] = r;
        return Task.FromResult(r);
    }

    public Task<VaultedCard> VaultCardAsync(string requestId, string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        Calls.Add("vault");
        return Task.FromResult(new VaultedCard($"TOKEN{++_n}", "VISA", card.Number[^4..], card.Expiry));
    }

    public Task DeleteVaultedCardAsync(string tokenId, CancellationToken ct)
    {
        Calls.Add("vault-delete");
        Deleted.Add(tokenId);
        return Task.CompletedTask;
    }

    public Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct) =>
        Task.FromResult(new TransactionPage(new List<PayPalTransaction>(), 1, 1, 0));
}
