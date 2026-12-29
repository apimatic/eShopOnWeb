using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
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

public record PpAuthorization(string Id, string? Status, decimal? Amount, string? Currency, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
public record PpCapture(string Id, string? Status, decimal? Amount, string? Currency, decimal? Gross, decimal? Fee, decimal? Net, string? InvoiceId);
public record PpRefund(string Id, string? Status, decimal? Amount, string? CustomId);
public record PpOrder(string Id, string? Status, bool NeedsPayerAction, PpAuthorization? Authorization, string? CardBrand, string? CardLast,
    IReadOnlyList<PpCapture> Captures, IReadOnlyList<PpRefund> Refunds);
public record PpToken(string Id, string? Brand, string? LastDigits, string? Expiry, string? Name);
public record PpTransaction(string? Id, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency, DateTimeOffset? InitiatedAt, string? InvoiceId);
public record PpTransactionPage(IReadOnlyList<PpTransaction> Items, int Page, int TotalPages);

/// <summary>
/// The only place the PayPal Server SDK is called. Every SDK failure leaves here as a <see cref="PaymentException"/>
/// carrying a caller-safe message. Writes are sent once (SDK retries off) and run on their own time budget;
/// reads keep the client's retries.
/// </summary>
public class PayPalApi
{
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalApi> _logger;

    public PayPalApi(PayPalServerSdkClient client, ILogger<PayPalApi> logger)
    {
        _client = client;
        _logger = logger;
    }

    public static string Money(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? ParseMoney(string? v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? ParseDate(string? v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    // ------------------------------------------------------------------ orders

    public async Task<string> CreateOrderAsync(decimal total, string currency, string customId, string requestId, CancellationToken ct)
    {
        var order = await Write("create PayPal order", (o, t) => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        CustomId = customId,
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = Money(total) }
                    }
                ]
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, o, t), (CreateOrderError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        return order.Id ?? throw new PaymentException(PaymentFailureKind.Unavailable, "PayPal returned an order without an id.");
    }

    public async Task<PpOrder> AuthorizeOrderAsync(string payPalOrderId, CardDetails? card, string? vaultId, string requestId, CancellationToken ct)
    {
        var cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = ToAddress(card.BillingAddress)
            };
        var response = await Write("authorize payment", (o, t) => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, o, t), (AuthorizeOrderError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);

        var unit = response.PurchaseUnits?.FirstOrDefault();
        var auth = unit?.Payments?.Authorizations?.FirstOrDefault();
        var needsAction = response.Status == OrderStatus.PayerActionRequired
            || (response.Links?.Any(l => l.Rel is "payer-action" or "approve") ?? false);
        return new PpOrder(response.Id ?? payPalOrderId, response.Status?.Value, needsAction, ToAuthorization(auth),
            response.PaymentSource?.Card?.Brand?.Value, response.PaymentSource?.Card?.LastDigits,
            [], []);
    }

    public async Task<PpOrder> GetOrderAsync(string payPalOrderId, CancellationToken ct)
    {
        var o = await Read("read PayPal order", (ro, t) => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, ro, t),
            (GetOrderError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        var payments = o.PurchaseUnits?.FirstOrDefault()?.Payments;
        return new PpOrder(o.Id ?? payPalOrderId, o.Status?.Value, false,
            ToAuthorization(payments?.Authorizations?.FirstOrDefault()), null, null,
            (payments?.Captures ?? []).Select(c => new PpCapture(c.Id ?? "", c.Status?.Value, ParseMoney(c.Amount?.Value), c.Amount?.CurrencyCode,
                ParseMoney(c.SellerReceivableBreakdown?.GrossAmount?.Value), ParseMoney(c.SellerReceivableBreakdown?.PaypalFee?.Value),
                ParseMoney(c.SellerReceivableBreakdown?.NetAmount?.Value), c.InvoiceId)).ToList(),
            (payments?.Refunds ?? []).Select(r => new PpRefund(r.Id ?? "", r.Status?.Value, ParseMoney(r.Amount?.Value), r.CustomId)).ToList());
    }

    // ---------------------------------------------------------------- payments

    public async Task<PpAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Read("read authorization", (ro, t) => _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, ro, t),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        return new PpAuthorization(a.Id ?? authorizationId, a.Status?.Value, ParseMoney(a.Amount?.Value), a.Amount?.CurrencyCode,
            ParseDate(a.CreateTime), ParseDate(a.ExpirationTime));
    }

    public async Task<PpAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken ct)
    {
        var a = await Write("renew authorization", (o, t) => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = Money(amount) } },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, o, t), (ReauthorizePaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        return new PpAuthorization(a.Id ?? authorizationId, a.Status?.Value, ParseMoney(a.Amount?.Value), a.Amount?.CurrencyCode,
            ParseDate(a.CreateTime), ParseDate(a.ExpirationTime));
    }

    public async Task<PpCapture> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId, string requestId, CancellationToken ct)
    {
        var c = await Write("capture payment", (o, t) => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = Money(amount) },
                FinalCapture = true,
                InvoiceId = invoiceId
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, o, t), (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        return ToCapture(c);
    }

    public async Task<PpCapture> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Read("read capture", (ro, t) => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, ro, t),
            (GetCapturedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        return ToCapture(c);
    }

    public async Task<string?> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Write("void authorization", (o, t) => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, o, t), (VoidPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        return a?.Status?.Value;
    }

    public async Task<PpRefund> RefundAsync(string captureId, decimal amount, string currency, string customId, string? note, string requestId, CancellationToken ct)
    {
        var r = await Write("refund payment", (o, t) => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            Body = new RefundRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = Money(amount) },
                CustomId = customId,
                NoteToPayer = note
            },
            PayPalRequestId = requestId,
            Prefer = "return=representation"
        }, o, t), (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details) : null, ct);
        return new PpRefund(r.Id ?? "", r.Status?.Value, ParseMoney(r.Amount?.Value), r.CustomId);
    }

    // ------------------------------------------------------------------- vault

    public async Task<PpToken> CreatePaymentTokenAsync(CardDetails card, string merchantCustomerId, string requestId, CancellationToken ct)
    {
        var t = await Write("save card", (o, ctok) => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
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
                        SecurityCode = card.SecurityCode,
                        BillingAddress = ToAddress(card.BillingAddress)
                    }
                }
            },
            PayPalRequestId = requestId
        }, o, ctok), (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Fail(x.Name, x.Message, x.DebugId, null, x.Details?.FirstOrDefault()?.Issue) : null, ct);
        var c = t.PaymentSource?.Card;
        return new PpToken(t.Id ?? throw new PaymentException(PaymentFailureKind.Unavailable, "PayPal returned a payment token without an id."),
            c?.Brand?.Value, c?.LastDigits, c?.Expiry, c?.Name);
    }

    public async Task DeletePaymentTokenAsync(string vaultId, CancellationToken ct)
    {
        await Write("delete saved card", async (o, t) =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, o, t);
                return true;
            },
            (DeletePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Fail(x.Name, x.Message, x.DebugId, null, x.Details?.FirstOrDefault()?.Issue) : null, ct);
    }

    // ---------------------------------------------------------------- reporting

    public async Task<PpTransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct)
    {
        var r = await Read("search transactions", (ro, t) => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = Rfc3339(start),
            EndDate = Rfc3339(end),
            Page = page,
            PageSize = pageSize,
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N"
        }, ro, t), (RawError e) => new Failure(null, e.ReadAsString(), null, null), ct);
        var items = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new PpTransaction(
            i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus, ParseMoney(i.TransactionAmount?.Value),
            i.TransactionAmount?.CurrencyCode, ParseDate(i.TransactionInitiationDate), i.InvoiceId)).ToList();
        return new PpTransactionPage(items, r.Page ?? page, r.TotalPages ?? 1);
    }

    public static string Rfc3339(DateTimeOffset d) => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ----------------------------------------------------------------- mapping

    private static Address? ToAddress(BillingAddressDetails? a) => a is null ? null : new Address
    {
        CountryCode = a.CountryCode,
        AddressLine1 = a.AddressLine1,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode
    };

    private static PpAuthorization? ToAuthorization(AuthorizationWithAdditionalData? a) => a?.Id is null ? null :
        new PpAuthorization(a.Id, a.Status?.Value, ParseMoney(a.Amount?.Value), a.Amount?.CurrencyCode, ParseDate(a.CreateTime), ParseDate(a.ExpirationTime));

    private static PpCapture ToCapture(CapturedPayment c) => new(c.Id ?? "", c.Status?.Value, ParseMoney(c.Amount?.Value), c.Amount?.CurrencyCode,
        ParseMoney(c.SellerReceivableBreakdown?.GrossAmount?.Value), ParseMoney(c.SellerReceivableBreakdown?.PaypalFee?.Value),
        ParseMoney(c.SellerReceivableBreakdown?.NetAmount?.Value), c.InvoiceId);

    private sealed record Failure(string? Name, string? Message, string? DebugId, string? Issue);

    private static Failure Fail(string? name, string? message, string? debugId, IReadOnlyList<ErrorDetails>? details, string? issue = null) =>
        new(name, message, debugId, issue ?? details?.FirstOrDefault()?.Issue);

    private Task<T> Write<T, TErr>(string op, Func<RequestOptions?, CancellationToken, Task<T>> call, Func<TErr, Failure?> read, CancellationToken ct) where TErr : class =>
        Run(op, true, call, read, ct);

    private Task<T> Read<T, TErr>(string op, Func<RequestOptions?, CancellationToken, Task<T>> call, Func<TErr, Failure?> read, CancellationToken ct) where TErr : class =>
        Run(op, false, call, read, ct);

    private async Task<T> Run<T, TErr>(string op, bool write, Func<RequestOptions?, CancellationToken, Task<T>> call, Func<TErr, Failure?> read, CancellationToken ct) where TErr : class
    {
        // A write runs on its own budget only: a caller hanging up never cuts it after PayPal may have acted.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        try
        {
            var result = await call(write ? SendOnce : null, cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            throw Translate(op, write, (int)ex.StatusCode, read(ex.Error), ex.Headers, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and the answer is unreadable -> unknown outcome.
            throw Translate(op, write, (int)ex.StatusCode, null, ex.Headers, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} timed out", op);
            throw Unknown(op, write, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation} connection failed", op);
            throw Unknown(op, write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials are missing or were refused while trying to {Operation}", op);
            throw new PaymentException(PaymentFailureKind.Unavailable, "The payment provider is unavailable (credentials).", inner: ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw Unknown(op, write, null);
        }
    }

    private static PaymentException Unknown(string op, bool write, Exception? inner) => write
        ? new PaymentException(PaymentFailureKind.OutcomeUnknown,
            $"The payment provider did not answer while trying to {op}; the outcome is unknown. Repeat the request or check the order's payment state.", inner: inner)
        : new PaymentException(PaymentFailureKind.Unavailable, $"The payment provider did not answer while trying to {op}.", inner: inner);

    private PaymentException Translate(string op, bool write, int status, Failure? f, System.Net.Http.Headers.HttpResponseHeaders? headers, Exception inner)
    {
        var debugId = f?.DebugId ?? HeaderValue(headers, "PayPal-Debug-Id");
        var code = f?.Issue ?? f?.Name;
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Code} debug_id={DebugId}", op, status, code, debugId);

        if (status is >= 200 and < 300)
            return write
                ? new PaymentException(PaymentFailureKind.OutcomeUnknown,
                    $"PayPal answered while trying to {op} but the answer could not be read; the outcome is unknown.", debugId: debugId, inner: inner)
                : new PaymentException(PaymentFailureKind.Unavailable, $"PayPal answered while trying to {op} with an unreadable response.", debugId: debugId, inner: inner);

        var detail = string.IsNullOrWhiteSpace(f?.Message) ? "" : $" {f!.Message}";
        return status switch
        {
            400 or 422 => new PaymentException(PaymentFailureKind.Rejected, $"PayPal refused to {op}: {code ?? "invalid request"}.{detail}".Trim(), code, debugId, inner),
            404 => new PaymentException(PaymentFailureKind.NotFound, $"PayPal could not find the resource needed to {op}.", code, debugId, inner),
            409 => new PaymentException(PaymentFailureKind.Conflict, $"PayPal refused to {op} in the current state: {code ?? "conflict"}.{detail}".Trim(), code, debugId, inner),
            401 or 403 => new PaymentException(PaymentFailureKind.Unavailable, $"The payment provider refused our credentials or permissions while trying to {op}.", code, debugId, inner),
            _ => new PaymentException(PaymentFailureKind.Unavailable, $"The payment provider is unavailable (HTTP {status}) while trying to {op}.", code, debugId, inner)
        };
    }

    private static string? HeaderValue(System.Net.Http.Headers.HttpResponseHeaders? headers, string name) =>
        headers is not null && headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}
