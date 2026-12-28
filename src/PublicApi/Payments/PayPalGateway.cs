using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only place that talks to PayPal. Wraps the paypal-server-sdk client, bounds each call, and turns
/// every SDK failure into a <see cref="PayPalException"/> (never carrying request bodies or card data).
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(60);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public static string FormatMoney(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);

    // ---- Orders ---------------------------------------------------------------------------------

    public Task<Order> CreateOrderAsync(string currency, decimal total, string customId, string requestId, CancellationToken ct) =>
        Write("CreateOrder", ct, t => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        CustomId = customId,
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = FormatMoney(total) },
                    },
                ],
            },
        }, cancellationToken: t), (CreateOrderError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task<OrderAuthorizeResponse> AuthorizeOrderAsync(string payPalOrderId, CardRequest card, string requestId, CancellationToken ct) =>
        Write("AuthorizeOrder", ct, t => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card },
            },
        }, cancellationToken: t), (AuthorizeOrderError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task<Order> GetOrderAsync(string payPalOrderId, CancellationToken ct) =>
        Read("GetOrder", ct, t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t),
            (GetOrderError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    // ---- Payments -------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Read("GetAuthorizedPayment", ct, t => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t),
            (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task<PaymentAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken ct) =>
        Write("ReauthorizePayment", ct, t => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = FormatMoney(amount) } },
        }, cancellationToken: t), (ReauthorizePaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task VoidAsync(string authorizationId, string requestId, CancellationToken ct) =>
        Write("VoidPayment", ct, async t =>
        {
            await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: t);
            return 0;
        }, (VoidPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task<CapturedPayment> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId, string requestId, CancellationToken ct) =>
        Write("CaptureAuthorizedPayment", ct, t => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Body = new CaptureRequest
            {
                Amount = new Money { CurrencyCode = currency, Value = FormatMoney(amount) },
                InvoiceId = invoiceId,
                FinalCapture = true,
            },
        }, cancellationToken: t), (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task<CapturedPayment> GetCaptureAsync(string captureId, CancellationToken ct) =>
        Read("GetCapturedPayment", ct, t => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t),
            (GetCapturedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task<Refund> RefundAsync(string captureId, decimal? amount, string currency, string customId, string requestId, CancellationToken ct) =>
        Write("RefundCapturedPayment", ct, t => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                CustomId = customId,
                Amount = amount is null ? null : new Money { CurrencyCode = currency, Value = FormatMoney(amount.Value) },
            },
        }, cancellationToken: t), (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    // ---- Vault ----------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentTokenAsync(PaymentTokenRequestCard card, string merchantCustomerId, string requestId, CancellationToken ct) =>
        Write("CreatePaymentToken", ct, t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new PaymentTokenRequestPaymentSource { Card = card },
            },
        }, cancellationToken: t), (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    public Task DeletePaymentTokenAsync(string vaultId, CancellationToken ct) =>
        Write("DeletePaymentToken", ct, async t =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: t);
            return 0;
        }, (DeletePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Fail(x.Name, x.Message, x.DebugId, x.Details?.FirstOrDefault()?.Issue) : null);

    // ---- Transaction search ---------------------------------------------------------------------

    public async Task<SearchResponse> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadBudget);
        try
        {
            return await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page,
            }, cancellationToken: cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            throw Wrap("SearchTransactions", ex, (int)ex.StatusCode, null, null, null, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw Translate("SearchTransactions", ex, isWrite: false);
        }
    }

    // ---- plumbing -------------------------------------------------------------------------------

    private record struct Failure(string? Name, string? Message, string? DebugId, string? Issue);
    private static Failure? Fail(string? name, string? message, string? debugId, string? issue) => new(name, message, debugId, issue);

    private Task<T> Read<T, TErr>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> call, Func<TErr, Failure?> read) where TErr : ApiError =>
        Run(op, ct, ReadBudget, false, call, read);

    private Task<T> Write<T, TErr>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> call, Func<TErr, Failure?> read) where TErr : ApiError =>
        // A write runs on its own budget, not on the caller's abort token: a caller that hangs up must not cut
        // a write PayPal is already carrying out; its retry then finds the record.
        Run(op, CancellationToken.None, WriteBudget, true, call, read);

    private async Task<T> Run<T, TErr>(string op, CancellationToken ct, TimeSpan budget, bool isWrite,
        Func<CancellationToken, Task<T>> call, Func<TErr, Failure?> read) where TErr : ApiError
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var f = read(ex.Error);
            string? name = f?.Name, message = f?.Message;
            if (f is null && ex.Error.TryGetRawError(out var raw)) message = $"HTTP {(int)raw.StatusCode}";
            throw Wrap(op, ex, (int)ex.StatusCode, name, message, f?.DebugId, false, f?.Issue);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw Translate(op, ex, isWrite);
        }
    }

    private PayPalException Translate(string op, Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                // 2xx: outcome unknown (it may have succeeded); otherwise only the error detail was lost.
                var ok = (int)rde.StatusCode is >= 200 and < 300;
                return Wrap(op, ex, (int)rde.StatusCode, null, "unreadable response", null, isWrite && ok);
            case ApiException api:
                return Wrap(op, ex, (int)api.StatusCode, null, null, null, false);
            case SdkTimeoutException:
            case SdkConnectionException:
                return Wrap(op, ex, null, null, "PayPal did not answer", null, isWrite);
            case AuthSchemeException:
                _logger.LogError(ex.InnerException, "PayPal credentials missing or rejected during {Operation}", op);
                return new PayPalException("A PayPal access token could not be obtained (credentials rejected or PayPal unreachable).", 401, null, null, false, ex);
            case OperationCanceledException:
                return Wrap(op, ex, null, null, "PayPal call timed out", null, isWrite);
            default:
                throw ex is SdkException ? new PayPalException("PayPal call failed.", null, null, null, isWrite, ex) : ex;
        }
    }

    private PayPalException Wrap(string op, Exception ex, int? status, string? name, string? message, string? debugId, bool unknown, string? issue = null)
    {
        _logger.LogWarning("PayPal {Operation} failed: status={Status} name={Name} issue={Issue} debugId={DebugId} unknown={Unknown}",
            op, status, name, issue, debugId, unknown);
        var text = string.IsNullOrWhiteSpace(message) ? $"PayPal {op} failed" : $"PayPal {op} failed: {message}";
        if (status is not null) text += $" (HTTP {status})";
        if (!string.IsNullOrWhiteSpace(issue)) text += $" [{issue}]";
        return new PayPalException(text, status, issue, debugId, unknown, ex);
    }
}
