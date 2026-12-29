using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CardInput(string Number, string Expiry, string SecurityCode, string? Name, string? AddressLine1, string? City, string? State, string? PostalCode, string CountryCode);

public record AuthorizationResult(string PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? ExpiresAt, decimal? Amount, string? CardBrand, string? CardLastDigits);
public record AuthInfo(string Id, string? Status, DateTimeOffset? ExpiresAt, decimal? Amount);
public record CaptureInfo(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string? Status, decimal? Amount);
public record VaultedCard(string Id, string? CustomerId, string? Brand, string? LastDigits, string? Expiry, string? Name);
public record TxnLine(string TransactionId, string? ReferenceId, string? ReferenceIdType, string? EventCode, string? Status, decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? InitiatedAt);
public record TxnSearchPage(IReadOnlyList<TxnLine> Lines, int TotalPages, int TotalItems, DateTimeOffset? LastRefreshed);

public interface IPayPalGateway
{
    Task<AuthorizationResult> AuthorizeAsync(string requestId, string referenceId, decimal amount, string currency, string? vaultId, CardInput? card, CancellationToken ct);
    Task<AuthorizationResult?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct);
    Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string authorizationId, string requestId, decimal amount, string currency, CancellationToken ct);
    Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, decimal amount, CancellationToken ct);
    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);
    Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, decimal amount, string currency, CancellationToken ct);
    Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string captureId, string requestId, decimal amount, string currency, string invoiceNote, CancellationToken ct);
    Task<VaultedCard> SaveCardAsync(string merchantCustomerId, CardInput card, CancellationToken ct);
    Task<VaultedCard?> GetVaultedCardAsync(string vaultId, CancellationToken ct);
    Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct);
    Task<TxnSearchPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct);
}

/// <summary>
/// The only class that talks to PayPal, and only through the PayPal Server SDK. Every write is sent once
/// (retries off); reads keep the client's retries. Card data is passed straight through and never logged.
/// </summary>
public class PayPalGateway : IPayPalGateway
{
    // One shared retries-off RequestOptions for every write: the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private const string Representation = "return=representation";
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- Orders: authorize

    public async Task<AuthorizationResult> AuthorizeAsync(string requestId, string referenceId, decimal amount, string currency, string? vaultId, CardInput? card, CancellationToken ct)
    {
        var cardRequest = vaultId != null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Number = card!.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                Name = card.Name,
                BillingAddress = ToAddress(card),
            };
        var money = MoneyFormat.ToWire(amount, currency);

        var order = await Guard<CreateOrderError>("CreateOrder", e => Detail(e.TryGetError(out var x) ? x : null)).Run( () => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new[]
                {
                    new PurchaseUnitRequest
                    {
                        ReferenceId = "default",
                        CustomId = referenceId,
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = money },
                    }
                },
                PaymentSource = new PaymentSource { Card = cardRequest },
            },
        }, SendOnce, ct));

        RejectApprovalChallenge(order.Status, order.Links);
        var result = ToAuthorizationResult(order.Id, order.PurchaseUnits, order.PaymentSource?.Card);
        if (result.AuthorizationId != null || order.Id == null) return result with { PayPalOrderId = order.Id ?? "" };

        // Created but not yet authorized: authorize it, same card source, same request id.
        var authorized = await Guard<AuthorizeOrderError>("AuthorizeOrder", e => Detail(e.TryGetError(out var x) ? x : null)).Run( () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = order.Id,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } },
        }, SendOnce, ct));
        RejectApprovalChallenge(authorized.Status, null);
        var second = ToAuthorizationResult(order.Id, authorized.PurchaseUnits, authorized.PaymentSource?.Card);
        return second with { PayPalOrderId = order.Id };
    }

    public async Task<AuthorizationResult?> FindAuthorizationAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Guard<GetOrderError>("GetOrder", e => Detail(e.TryGetError(out var x) ? x : null)).Run(
            () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct));
        var result = ToAuthorizationResult(order.Id, order.PurchaseUnits, order.PaymentSource?.Card);
        return result.AuthorizationId == null ? null : result;
    }

    private static AuthorizationResult ToAuthorizationResult(string? orderId, IReadOnlyList<PurchaseUnit>? units, CardResponse? card)
    {
        var auth = units?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return new AuthorizationResult(orderId ?? "", auth?.Id, auth?.Status?.Value, ParseTime(auth?.ExpirationTime),
            MoneyFormat.FromWire(auth?.Amount?.Value), card?.Brand?.Value, card?.LastDigits);
    }

    private static void RejectApprovalChallenge(PayPalServerSdk.Models.Enums.OrderStatus? status, IReadOnlyList<LinkDescription>? links)
    {
        var needs = (status != null && status == PayPalServerSdk.Models.Enums.OrderStatus.PayerActionRequired)
                    || (links?.Any(l => l.Rel is "payer-action" or "approve") ?? false);
        if (needs)
            throw new PaymentException(422, "payer_action_required", "PayPal requires the shopper to approve this card payment in a browser, which this API does not support.");
    }

    // ---------------------------------------------------------------- Payments

    public async Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Guard<GetAuthorizedPaymentError>("GetAuthorizedPayment", e => Detail(e.TryGetError(out var x) ? x : null)).Run(
            () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct));
        return ToAuth(a);
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, string requestId, decimal amount, string currency, CancellationToken ct)
    {
        var c = await Guard<CaptureAuthorizedPaymentError>("CaptureAuthorizedPayment", e => Detail(e.TryGetError(out var x) ? x : null)).Run( () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = MoneyFormat.ToWire(amount, currency) },
                FinalCapture = true,
            },
        }, SendOnce, ct));
        return ToCapture(c);
    }

    public async Task<CaptureInfo?> FindCaptureAsync(string payPalOrderId, decimal amount, CancellationToken ct)
    {
        var order = await Guard<GetOrderError>("GetOrder", e => Detail(e.TryGetError(out var x) ? x : null)).Run(
            () => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct));
        var cap = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault(c => MoneyFormat.FromWire(c.Amount?.Value) == amount);
        return cap?.Id == null ? null : await GetCaptureAsync(cap.Id, ct);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Guard<GetCapturedPaymentError>("GetCapturedPayment", e => Detail(e.TryGetError(out var x) ? x : null)).Run(
            () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct));
        return ToCapture(c);
    }

    public async Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, decimal amount, string currency, CancellationToken ct)
    {
        var a = await Guard<ReauthorizePaymentError>("ReauthorizePayment", e => Detail(e.TryGetError(out var x) ? x : null)).Run( () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = MoneyFormat.ToWire(amount, currency) } },
        }, SendOnce, ct));
        return ToAuth(a);
    }

    public async Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Guard<VoidPaymentError>("VoidPayment", e => Detail(e.TryGetError(out var x) ? x : null)).Run( () => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = Representation,
        }, SendOnce, ct));
        return ToAuth(a);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, string requestId, decimal amount, string currency, string invoiceNote, CancellationToken ct)
    {
        var r = await Guard<RefundCapturedPaymentError>("RefundCapturedPayment", e => Detail(e.TryGetError(out var x) ? x : null)).Run( () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = MoneyFormat.ToWire(amount, currency) },
                NoteToPayer = invoiceNote,
            },
        }, SendOnce, ct));
        if (r.Id == null) throw new PaymentException(502, "provider_error", "PayPal returned a refund without an id.", outcomeUnknown: true);
        return new RefundInfo(r.Id, r.Status?.Value, MoneyFormat.FromWire(r.Amount?.Value));
    }

    private static AuthInfo ToAuth(PaymentAuthorization a) =>
        new(a.Id ?? "", a.Status?.Value, ParseTime(a.ExpirationTime), MoneyFormat.FromWire(a.Amount?.Value));

    private static CaptureInfo ToCapture(CapturedPayment c) => new(c.Id ?? "", c.Status?.Value, MoneyFormat.FromWire(c.Amount?.Value),
        MoneyFormat.FromWire(c.SellerReceivableBreakdown?.PaypalFee?.Value), MoneyFormat.FromWire(c.SellerReceivableBreakdown?.NetAmount?.Value));

    // ---------------------------------------------------------------- Vault

    public async Task<VaultedCard> SaveCardAsync(string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        var token = await Guard<CreatePaymentTokenError>("CreatePaymentToken", e => VaultDetail(e)).Run(() => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = Guid.NewGuid().ToString("N"),
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        Name = card.Name,
                        BillingAddress = ToAddress(card),
                    },
                },
            },
        }, SendOnce, ct));
        if (token.Id == null) throw new PaymentException(502, "provider_error", "PayPal returned a saved card without an id.", outcomeUnknown: true);
        return ToVaulted(token);
    }

    public async Task<VaultedCard?> GetVaultedCardAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            var t = await Guard<GetPaymentTokenError>("GetPaymentToken", e => VaultDetail(e)).Run(() => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, cancellationToken: ct));
            return ToVaulted(t);
        }
        catch (PaymentException ex) when (ex.StatusCode == 404 || ex.Issue == "INVALID_RESOURCE_ID")
        {
            return null;
        }
    }

    public async Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct)
    {
        await Guard<DeletePaymentTokenError>("DeletePaymentToken", e => VaultDetail(e)).Run<object?>(async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, SendOnce, ct);
            return null;
        });
    }

    private static VaultedCard ToVaulted(PaymentTokenResponse t)
    {
        var card = t.PaymentSource?.Card;
        return new VaultedCard(t.Id ?? "", t.Customer?.MerchantCustomerId ?? t.Customer?.Id, card?.Brand?.Value, card?.LastDigits, card?.Expiry, card?.Name);
    }

    // ---------------------------------------------------------------- Transaction search

    public async Task<TxnSearchPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct)
    {
        var r = await CallRaw("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = Rfc3339(from),
            EndDate = Rfc3339(to),
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N",
            PageSize = 500,
            Page = page,
        }, cancellationToken: ct));
        var lines = (r.TransactionDetails ?? Array.Empty<TransactionDetails>())
            .Select(d => d.TransactionInfo)
            .Where(i => i?.TransactionId != null)
            .Select(i => new TxnLine(i!.TransactionId!, i.PaypalReferenceId, i.PaypalReferenceIdType?.Value, i.TransactionEventCode, i.TransactionStatus,
                MoneyFormat.FromWire(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode, MoneyFormat.FromWire(i.FeeAmount?.Value),
                ParseTime(i.TransactionInitiationDate)))
            .ToList();
        return new TxnSearchPage(lines, r.TotalPages ?? 0, r.TotalItems ?? 0, ParseTime(r.LastRefreshedDatetime));
    }

    private static string Rfc3339(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- helpers

    private static Address ToAddress(CardInput c) => new()
    {
        AddressLine1 = c.AddressLine1,
        AdminArea2 = c.City,
        AdminArea1 = c.State,
        PostalCode = c.PostalCode,
        CountryCode = c.CountryCode,
    };

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private record ErrorInfo(string? Name, string? Message, string? DebugId, string? Issue);

    private static ErrorInfo? Detail(PayPalServerSdk.Models.Error? e) =>
        e == null ? null : new ErrorInfo(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    private static ErrorInfo? VaultDetail(DeletePaymentTokenError e) =>
        e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null;
    private static ErrorInfo? VaultDetail(CreatePaymentTokenError e) =>
        e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null;
    private static ErrorInfo? VaultDetail(GetPaymentTokenError e) =>
        e.TryGetErrorPaymentMethodTokens(out var x) ? new ErrorInfo(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null;

    private Runner<TErr> Guard<TErr>(string op, Func<TErr, ErrorInfo?> detail) where TErr : PayPalServerSdk.Core.ErrorResponse.ApiError =>
        new(this, op, detail);

    private sealed class Runner<TErr> where TErr : PayPalServerSdk.Core.ErrorResponse.ApiError
    {
        private readonly PayPalGateway _g;
        private readonly string _op;
        private readonly Func<TErr, ErrorInfo?> _detail;
        public Runner(PayPalGateway g, string op, Func<TErr, ErrorInfo?> detail) { _g = g; _op = op; _detail = detail; }

        public async Task<T> Run<T>(Func<Task<T>> call)
        {
            // Writes are every operation that is not a Get*/Search* read.
            var write = !_op.StartsWith("Get", StringComparison.Ordinal);
            try
            {
                var r = await call();
                _g._logger.LogInformation("PayPal {Operation} ok", _op);
                return r;
            }
            catch (ApiException<TErr> ex)
            {
                throw _g.Translate(_op, ex.StatusCode, _detail(ex.Error), ex);
            }
            catch (Exception ex) when (ex is not PaymentException)
            {
                throw _g.TranslateTransport(_op, ex, write);
            }
        }
    }

    private async Task<T> CallRaw<T>(string op, Func<Task<T>> call)
    {
        try
        {
            var r = await call();
            _logger.LogInformation("PayPal {Operation} ok", op);
            return r;
        }
        catch (ApiException<PayPalServerSdk.Core.ErrorResponse.RawError> ex)
        {
            throw Translate(op, ex.StatusCode, null, ex);
        }
        catch (Exception ex) when (ex is not PaymentException)
        {
            throw TranslateTransport(op, ex, false);
        }
    }

    private PaymentException Translate(string op, HttpStatusCode status, ErrorInfo? info, Exception ex)
    {
        var code = (int)status;
        var msg = info?.Message ?? info?.Name ?? $"PayPal answered {code}.";
        if (code >= 500)
        {
            _logger.LogError("PayPal {Operation} failed: HTTP {Status} {Name} debug_id={DebugId}", op, code, info?.Name, info?.DebugId);
            return new PaymentException(502, "provider_error", $"PayPal could not process the request ({op}).", info?.DebugId, issue: info?.Issue, inner: ex);
        }
        _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} issue={Issue} debug_id={DebugId}", op, code, info?.Name, info?.Issue, info?.DebugId);
        // Our credentials / our quota are not the caller's fault.
        if (code is 401 or 403) return new PaymentException(502, "provider_auth", "PayPal rejected this application's credentials or permissions.", info?.DebugId, issue: info?.Issue, inner: ex);
        if (code == 429) return new PaymentException(503, "provider_busy", "PayPal is throttling requests; try again shortly.", info?.DebugId, issue: info?.Issue, inner: ex);
        // 404 from PayPal for an id we stored is still a refusal the caller can act on; report it as a 422 so it is not confused with eShop's own 404.
        var outStatus = code == 404 ? 422 : code;
        return new PaymentException(outStatus, "payment_refused", msg, info?.DebugId, issue: info?.Issue ?? info?.Name, inner: ex)
        { };
    }

    private PaymentException TranslateTransport(string op, Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
            {
                var ok = (int)rde.StatusCode is >= 200 and < 300;
                _logger.LogError(rde, "PayPal {Operation} returned an unreadable body (HTTP {Status})", op, (int)rde.StatusCode);
                var code = (int)rde.StatusCode;
                if (ok) return new PaymentException(502, "provider_error", "PayPal's response could not be read; the outcome is unknown.", outcomeUnknown: write);
                if (code is 401 or 403 or 429 or >= 500) return new PaymentException(502, "provider_error", "PayPal could not process the request.");
                return new PaymentException(code == 404 ? 422 : code, "payment_refused", "PayPal refused the request.");
            }
            case ApiException api:
                _logger.LogError("PayPal {Operation} failed with HTTP {Status}", op, (int)api.StatusCode);
                return new PaymentException(502, "provider_error", "PayPal could not process the request.", outcomeUnknown: false);
            case SdkTimeoutException:
                _logger.LogError(ex, "PayPal {Operation} timed out", op);
                return new PaymentException(504, "provider_timeout", write ? "PayPal did not answer in time; the outcome is unknown." : "PayPal did not answer in time.", outcomeUnknown: write);
            case SdkConnectionException:
                _logger.LogError(ex, "PayPal {Operation} connection failure", op);
                return new PaymentException(502, "provider_unreachable", write ? "PayPal could not be reached reliably; the outcome is unknown." : "PayPal could not be reached.", outcomeUnknown: write);
            case AuthSchemeException:
                _logger.LogError(ex, "PayPal {Operation}: authentication failed", op);
                return new PaymentException(502, "provider_auth", "This application could not authenticate to PayPal.");
            default:
                throw ex;
        }
    }
}
