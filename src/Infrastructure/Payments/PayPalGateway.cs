using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public enum PayPalFailureKind
{
    /// <summary>PayPal answered and refused the request (4xx).</summary>
    Rejected,
    /// <summary>Our credentials / quota / PayPal itself failed: not the caller's fault.</summary>
    Provider,
    /// <summary>No usable answer (timeout, dropped connection, unreadable 2xx): the write may or may not have landed.</summary>
    Unknown
}

/// <summary>An SDK failure reduced to caller-safe facts (never card data, never SDK type names).</summary>
public class PayPalFailure : Exception
{
    public PayPalFailure(PayPalFailureKind kind, string operation, int? status, string? issue, string? description, string? debugId, Exception inner)
        : base($"PayPal {operation} failed" + (status.HasValue ? $" (HTTP {status})" : "") + (issue != null ? $": {issue}" : ""), inner)
    {
        Kind = kind; Operation = operation; Status = status; Issue = issue; Description = description; DebugId = debugId;
    }

    public PayPalFailureKind Kind { get; }
    public string Operation { get; }
    public int? Status { get; }
    public string? Issue { get; }
    public string? Description { get; }
    public string? DebugId { get; }

    public string Detail => string.Join(" ", new[] { Issue, Description }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } d
        ? d + (DebugId != null ? $" (PayPal debug id {DebugId})" : "")
        : (DebugId != null ? $"PayPal debug id {DebugId}" : "no detail returned");
}

public record AuthInfo(string Id, string Status, decimal Amount, string Currency, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
public record AuthorizeResult(bool PayerActionRequired, string? OrderStatus, AuthInfo? Authorization, string? CardBrand, string? CardLastDigits);
public record CaptureInfo(string Id, string Status, decimal Amount, string Currency, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string Status, decimal Amount, string? CustomId);
public record VaultInfo(string Id, string? Brand, string? LastDigits, string? Expiry, string? Name, bool ApprovalRequired);
public record TxnInfo(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, string? Amount, string? Currency, string? InitiatedAt, string? InvoiceId, string? CustomField);
public record TxnPage(IReadOnlyList<TxnInfo> Items, int Page, int TotalPages, string? LastRefreshed);

/// <summary>The one place the PayPal Server SDK is called. Every write carries a real PayPalRequestId.</summary>
public interface IPayPalGateway
{
    Task<string> CreateOrderAsync(string requestId, string orderRef, string invoiceId, string value, string currency, CancellationToken ct);
    Task<AuthorizeResult> AuthorizeAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct);
    Task<AuthInfo?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct);
    Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthInfo> ReauthorizeAsync(string requestId, string authorizationId, string value, string currency, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, string value, string currency, CancellationToken ct);
    Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, CancellationToken ct);
    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);
    Task VoidAsync(string requestId, string authorizationId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string requestId, string captureId, string value, string currency, string customId, CancellationToken ct);
    Task<RefundInfo?> FindRefundAsync(string payPalOrderId, string customId, CancellationToken ct);
    Task<VaultInfo> CreateVaultedCardAsync(string requestId, string merchantCustomerId, CardInput card, CancellationToken ct);
    Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct);
    Task<TxnPage> SearchTransactionsAsync(string startDate, string endDate, int page, int pageSize, CancellationToken ct);
}

public class PayPalGateway : IPayPalGateway
{
    private const string Representation = "return=representation";
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---- error boundary: one ladder for every call --------------------------------------------------

    private async Task<T> Run<T, TErr>(string op, Func<Task<T>> call, Func<TErr, (string? Issue, string? Desc, string? DebugId)> read)
        where TErr : class
    {
        try
        {
            var result = await call();
            _logger.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            var (issue, desc, debug) = read(ex.Error);
            throw Fail(op, (int)ex.StatusCode, issue, desc, debug, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and we cannot read the outcome. Otherwise only the error detail was lost.
            var kind = (int)ex.StatusCode is >= 200 and < 300 ? PayPalFailureKind.Unknown : ClassifyStatus((int)ex.StatusCode);
            _logger.LogWarning("PayPal {Operation} returned an unreadable body (HTTP {Status})", op, (int)ex.StatusCode);
            throw new PayPalFailure(kind, op, (int)ex.StatusCode, null, "PayPal returned a response that could not be processed.", null, ex);
        }
        catch (ApiException ex)
        {
            throw Fail(op, (int)ex.StatusCode, null, null, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out; outcome unknown", op);
            throw new PayPalFailure(PayPalFailureKind.Unknown, op, null, "TIMEOUT", "PayPal did not answer in time.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} lost the connection; outcome unknown", op);
            throw new PayPalFailure(PayPalFailureKind.Unknown, op, null, "CONNECTION", "PayPal could not be reached.", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were rejected or are missing for {Operation}", op);
            throw new PayPalFailure(PayPalFailureKind.Provider, op, null, "AUTHENTICATION", "The merchant's PayPal credentials were not accepted.", null, ex);
        }
    }

    private PayPalFailure Fail(string op, int status, string? issue, string? desc, string? debugId, Exception ex)
    {
        var kind = ClassifyStatus(status);
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} issue={Issue} debugId={DebugId}", op, status, issue, debugId);
        return new PayPalFailure(kind, op, status, issue, desc, debugId, ex);
    }

    private static PayPalFailureKind ClassifyStatus(int status) => status switch
    {
        401 or 403 or 429 => PayPalFailureKind.Provider,
        >= 400 and < 500 => PayPalFailureKind.Rejected,
        _ => PayPalFailureKind.Provider
    };

    private static (string?, string?, string?) Read(PayPalServerSdk.Models.Error? e) =>
        e == null ? (null, null, null)
                  : (e.Details?.FirstOrDefault()?.Issue ?? e.Name, e.Details?.FirstOrDefault()?.Description ?? e.Message, e.DebugId);

    private static (string?, string?, string?) ReadVault(ErrorPaymentMethodTokens? e) =>
        e == null ? (null, null, null)
                  : (e.Details?.FirstOrDefault()?.Issue ?? e.Name, e.Details?.FirstOrDefault()?.Description ?? e.Message, e.DebugId);

    private static string Money(string value) => value;
    private static decimal Dec(string? s) => decimal.Parse(s ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture);
    private static DateTimeOffset? Dt(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static bool IsUsable(AuthorizationStatus? s) =>
        s != null && (s.Is("CREATED") || s.Is("PENDING") || s.Is("CAPTURED") || s.Is("PARTIALLY_CAPTURED"));

    private static AuthInfo? ToAuth(string? id, AuthorizationStatus? status, PayPalServerSdk.Models.Money? amount, string? created, string? expires) =>
        id == null ? null : new AuthInfo(id, status?.Value ?? "UNKNOWN", Dec(amount?.Value), amount?.CurrencyCode ?? "", Dt(created), Dt(expires));

    private static CaptureInfo ToCapture(string? id, CaptureStatus? status, PayPalServerSdk.Models.Money? amount, SellerReceivableBreakdown? b) =>
        new(id ?? throw new InvalidOperationException("PayPal capture had no id"), status?.Value ?? "UNKNOWN", Dec(amount?.Value), amount?.CurrencyCode ?? "",
            b?.PaypalFee == null ? null : Dec(b.PaypalFee.Value), b?.NetAmount == null ? null : Dec(b.NetAmount.Value));

    // ---- operations ---------------------------------------------------------------------------------

    public Task<string> CreateOrderAsync(string requestId, string orderRef, string invoiceId, string value, string currency, CancellationToken ct) =>
        Run<string, CreateOrderError>("CreateOrder", async () =>
        {
            var order = await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            ReferenceId = "default",
                            CustomId = orderRef,
                            InvoiceId = invoiceId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = value }
                        }
                    ]
                }
            }, cancellationToken: ct);
            return order.Id ?? throw new InvalidOperationException("PayPal order had no id");
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public Task<AuthorizeResult> AuthorizeAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct) =>
        Run<AuthorizeResult, AuthorizeOrderError>("AuthorizeOrder", async () =>
        {
            var source = vaultId != null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest { Name = card!.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode };
            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = source } }
            }, cancellationToken: ct);

            var payerAction = (r.Status != null && r.Status.Is("PAYER_ACTION_REQUIRED")) ||
                              (r.Links?.Any(l => l.Rel == "payer-action" || l.Rel == "approve") ?? false);
            var a = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            var info = a == null ? null : ToAuth(a.Id, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
            var c = r.PaymentSource?.Card;
            return new AuthorizeResult(payerAction, r.Status?.Value, info, c?.Brand?.ToString(), c?.LastDigits);
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public async Task<AuthInfo?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await GetOrder(payPalOrderId, ct);
        var a = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?
            .FirstOrDefault(x => IsUsable(x.Status));
        return a == null ? null : ToAuth(a.Id, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
    }

    private Task<PayPalServerSdk.Models.Order> GetOrder(string payPalOrderId, CancellationToken ct) =>
        Run<PayPalServerSdk.Models.Order, GetOrderError>("GetOrder", () =>
            _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Run<AuthInfo, GetAuthorizedPaymentError>("GetAuthorizedPayment", async () =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
            return ToAuth(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime)!;
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public Task<AuthInfo> ReauthorizeAsync(string requestId, string authorizationId, string value, string currency, CancellationToken ct) =>
        Run<AuthInfo, ReauthorizePaymentError>("ReauthorizePayment", async () =>
        {
            var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = new PayPalServerSdk.Models.Money { CurrencyCode = currency, Value = value } }
            }, cancellationToken: ct);
            return ToAuth(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime)!;
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, string value, string currency, CancellationToken ct) =>
        Run<CaptureInfo, CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", async () =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new PayPalServerSdk.Models.Money { CurrencyCode = currency, Value = value },
                    FinalCapture = true
                }
            }, cancellationToken: ct);
            return ToCapture(c.Id, c.Status, c.Amount, c.SellerReceivableBreakdown);
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public async Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await GetOrder(payPalOrderId, ct);
        var c = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?
            .FirstOrDefault(x => x.Status == null || !(x.Status.Is("DECLINED") || x.Status.Is("FAILED")));
        return c == null ? null : ToCapture(c.Id, c.Status, c.Amount, c.SellerReceivableBreakdown);
    }

    public Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Run<CaptureInfo, GetCapturedPaymentError>("GetCapturedPayment", async () =>
        {
            var c = await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct);
            return ToCapture(c.Id ?? captureId, c.Status, c.Amount, c.SellerReceivableBreakdown);
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public Task VoidAsync(string requestId, string authorizationId, CancellationToken ct) =>
        Run<bool, VoidPaymentError>("VoidPayment", async () =>
        {
            await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: ct);
            return true;
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public Task<RefundInfo> RefundAsync(string requestId, string captureId, string value, string currency, string customId, CancellationToken ct) =>
        Run<RefundInfo, RefundCapturedPaymentError>("RefundCapturedPayment", async () =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest
                {
                    Amount = new PayPalServerSdk.Models.Money { CurrencyCode = currency, Value = value },
                    CustomId = customId
                }
            }, cancellationToken: ct);
            return new RefundInfo(r.Id ?? throw new InvalidOperationException("PayPal refund had no id"), r.Status?.Value ?? "UNKNOWN",
                r.Amount == null ? Dec(value) : Dec(r.Amount.Value), r.CustomId);
        }, e => e.TryGetError(out var x) ? Read(x) : (null, null, null));

    public async Task<RefundInfo?> FindRefundAsync(string payPalOrderId, string customId, CancellationToken ct)
    {
        var order = await GetOrder(payPalOrderId, ct);
        var r = order.PurchaseUnits?.SelectMany(p => p.Payments?.Refunds ?? []).FirstOrDefault(x => x.CustomId == customId);
        return r == null || r.Id == null ? null : new RefundInfo(r.Id, r.Status?.Value ?? "UNKNOWN", Dec(r.Amount?.Value), r.CustomId);
    }

    public Task<VaultInfo> CreateVaultedCardAsync(string requestId, string merchantCustomerId, CardInput card, CancellationToken ct) =>
        Run<VaultInfo, CreatePaymentTokenError>("CreatePaymentToken", async () =>
        {
            var t = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.Name,
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode
                        }
                    }
                }
            }, cancellationToken: ct);
            var c = t.PaymentSource?.Card;
            var approval = t.Links?.Any(l => l.Rel == "approve" || l.Rel == "payer-action") ?? false;
            return new VaultInfo(t.Id ?? throw new InvalidOperationException("PayPal vault token had no id"), c?.Brand?.ToString(), c?.LastDigits, c?.Expiry, c?.Name, approval);
        }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? ReadVault(x) : (null, null, null));

    public async Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await Run<bool, DeletePaymentTokenError>("DeletePaymentToken", async () =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: ct);
                return true;
            }, e => e.TryGetErrorPaymentMethodTokens(out var x) ? ReadVault(x) : (null, null, null));
        }
        catch (PayPalFailure f) when (f.Status == 404)
        {
            // already gone: the delete is done
        }
    }

    public async Task<TxnPage> SearchTransactionsAsync(string startDate, string endDate, int page, int pageSize, CancellationToken ct)
    {
        var r = await Run<SearchResponse, RawError>("SearchTransactions", () =>
            _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = startDate,
                EndDate = endDate,
                Page = page,
                PageSize = pageSize,
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N"
            }, cancellationToken: ct),
            e => (null, TryBody(e), null));
        var items = (r.TransactionDetails ?? [])
            .Select(d => d.TransactionInfo)
            .Where(i => i != null)
            .Select(i => new TxnInfo(i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
                i.TransactionAmount?.Value, i.TransactionAmount?.CurrencyCode, i.TransactionInitiationDate, i.InvoiceId, i.CustomField))
            .ToList();
        return new TxnPage(items, r.Page ?? page, r.TotalPages ?? 1, r.LastRefreshedDatetime);
    }

    private static string? TryBody(RawError e)
    {
        try { var s = e.ReadAsString(); return s.Length > 300 ? s[..300] : s; } catch { return null; }
    }
}
