using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only place that talks to PayPal. Every write is sent exactly once (SDK retries off) on its own time budget;
/// reads keep the client's retries and honour the caller's cancellation. Failures are translated into
/// <see cref="PaymentException"/>s; request bodies (card data) are never logged.
/// </summary>
public class PayPalGateway
{
    // One instance for every non-GET call: the SDK must never resend a write.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(60);
    private const string Representation = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---- Orders -----------------------------------------------------------------------------------------------

    public Task<Order> CreateOrder(string requestId, string currency, string value, string invoiceId, string customId) =>
        Write("CreateOrder", requestId, e => Err(e), () => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Body = new OrderRequest
            {
                Intent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = value },
                        InvoiceId = invoiceId,
                        CustomId = customId,
                    }
                ],
            },
        }, WriteOptions));

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string requestId, string payPalOrderId, CardRequest card) =>
        Write("AuthorizeOrder", requestId, e => Err(e), () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card },
            },
        }, WriteOptions));

    public Task<Order> GetOrder(string payPalOrderId, CancellationToken ct) =>
        Read("GetOrder", ct, e => Err(e), t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t));

    // ---- Payments ---------------------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct) =>
        Read("GetAuthorizedPayment", ct, e => Err(e), t => _client.Payments.GetAuthorizedPayment(
            new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t));

    public Task<PaymentAuthorization> Reauthorize(string requestId, string authorizationId, Money amount) =>
        Write("ReauthorizePayment", requestId, e => Err(e), () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new ReauthorizeRequest { Amount = amount },
        }, WriteOptions));

    public Task<CapturedPayment> Capture(string requestId, string authorizationId, Money amount, string invoiceId) =>
        Write("CaptureAuthorizedPayment", requestId, e => Err(e), () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new CaptureRequest { Amount = amount, FinalCapture = true },
        }, WriteOptions));

    public Task<CapturedPayment> GetCapture(string captureId, CancellationToken ct) =>
        Read("GetCapturedPayment", ct, e => Err(e), t => _client.Payments.GetCapturedPayment(
            new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t));

    public Task<PaymentAuthorization> Void(string requestId, string authorizationId) =>
        Write("VoidPayment", requestId, e => Err(e), () => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
        }, WriteOptions));

    public Task<Refund> Refund(string requestId, string captureId, Money amount, string customId, string? note) =>
        Write("RefundCapturedPayment", requestId, e => Err(e), () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new RefundRequest { Amount = amount, CustomId = customId, NoteToPayer = note },
        }, WriteOptions));

    // ---- Vault ------------------------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentToken(string requestId, PaymentTokenRequestCard card, string merchantCustomerId) =>
        Write("CreatePaymentToken", requestId, e => Tok(e), () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource { Card = card },
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
            },
        }, WriteOptions));

    public Task<PaymentTokenResponse> GetPaymentToken(string tokenId, CancellationToken ct) =>
        Read("GetPaymentToken", ct, e => Tok(e), t => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, cancellationToken: t));

    public async Task DeletePaymentToken(string tokenId)
    {
        // DELETE has no request-id member; WriteOptions (retries off) stops the SDK resending it.
        await Write<object?>("DeletePaymentToken", tokenId, e => Tok(e), async () =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, WriteOptions);
            return null;
        });
    }

    // ---- Reporting --------------------------------------------------------------------------------------------

    public Task<SearchResponse> SearchTransactions(string start, string end, int page, CancellationToken ct) =>
        Read("SearchTransactions", ct, null, t => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = start,
            EndDate = end,
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N",
            PageSize = 500,
            Page = page,
        }, cancellationToken: t));

    // ---- plumbing ---------------------------------------------------------------------------------------------

    private static (string?, string?, string?) Err(ApiError e) => e switch
    {
        _ => Extract(e),
    };
    private static (string?, string?, string?) Tok(ApiError e) => Extract(e);

    private static (string?, string?, string?) Extract(ApiError e)
    {
        switch (e)
        {
            case CreateOrderError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case AuthorizeOrderError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case GetOrderError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case GetAuthorizedPaymentError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case ReauthorizePaymentError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case CaptureAuthorizedPaymentError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case GetCapturedPaymentError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case VoidPaymentError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case RefundCapturedPaymentError x when x.TryGetError(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case CreatePaymentTokenError x when x.TryGetErrorPaymentMethodTokens(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case GetPaymentTokenError x when x.TryGetErrorPaymentMethodTokens(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            case DeletePaymentTokenError x when x.TryGetErrorPaymentMethodTokens(out var v): return Pack(v.Name, v.Message, v.DebugId, v.Details?.Select(d => (d.Issue, d.Description)));
            default: return (null, null, null);
        }
    }

    // The first issue code is the useful discriminator (e.g. INSTRUMENT_DECLINED); field values are never carried.
    private static (string?, string?, string?) Pack(string name, string message, string debugId, IEnumerable<(string Issue, string? Description)>? issues)
    {
        var first = issues?.FirstOrDefault();
        if (first is null || first.Value.Issue is null) return (name, message, debugId);
        return (first.Value.Issue, string.IsNullOrWhiteSpace(first.Value.Description) ? message : first.Value.Description, debugId);
    }

    private Task<T> Write<T>(string op, string requestId, Func<ApiError, (string?, string?, string?)> extract, Func<Task<T>> call)
    {
        _logger.LogInformation("PayPal {Operation} start (request id {RequestId})", op, requestId);
        return Run(op, extract, async () =>
        {
            // Writes run on their own budget, not on the HTTP request's abort token: a hang-up must not cut a call
            // after PayPal may have acted.
            return await call().WaitAsync(WriteBudget);
        });
    }

    private async Task<T> Read<T>(string op, CancellationToken ct, Func<ApiError, (string?, string?, string?)>? extract,
        Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadBudget);
        return await Run(op, extract, () => call(cts.Token));
    }

    private async Task<T> Run<T>(string op, Func<ApiError, (string?, string?, string?)>? extract, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            // Typed error body, when the operation has one. Reached through the concrete exception type below.
            var (name, message, debugId) = ExtractFrom(ex, extract);
            _logger.LogWarning("PayPal {Operation} answered HTTP {Status} {Name}: {Message} (debug id {DebugId})", op, (int)ex.StatusCode, name, message, debugId);
            throw Classify(ex, name, message, debugId);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} timed out: outcome unknown", op);
            throw new PayPalOutcomeUnknownException("PayPal did not answer in time; the outcome is unknown.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} connection failure: outcome unknown", op);
            throw new PayPalOutcomeUnknownException("PayPal could not be reached cleanly; the outcome is unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: credentials missing or rejected", op);
            throw new PaymentException(502, "PAYPAL_UNAVAILABLE", "The payment provider is unavailable.", null, ex);
        }
        catch (TimeoutException ex)
        {
            _logger.LogError(ex, "PayPal {Operation} exceeded its time budget: outcome unknown", op);
            throw new PayPalOutcomeUnknownException("PayPal did not answer in time; the outcome is unknown.", ex);
        }
        catch (OperationCanceledException ex) when (!ex.CancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "PayPal {Operation} exceeded its time budget: outcome unknown", op);
            throw new PayPalOutcomeUnknownException("PayPal did not answer in time; the outcome is unknown.", ex);
        }
    }

    // ApiException<TError> is sealed per TError; resolve the typed body through the known error types.
    private static (string?, string?, string?) ExtractFrom(ApiException ex, Func<ApiError, (string?, string?, string?)>? _)
    {
        switch (ex)
        {
            case ApiException<CreateOrderError> e: return Extract(e.Error);
            case ApiException<AuthorizeOrderError> e: return Extract(e.Error);
            case ApiException<GetOrderError> e: return Extract(e.Error);
            case ApiException<GetAuthorizedPaymentError> e: return Extract(e.Error);
            case ApiException<ReauthorizePaymentError> e: return Extract(e.Error);
            case ApiException<CaptureAuthorizedPaymentError> e: return Extract(e.Error);
            case ApiException<GetCapturedPaymentError> e: return Extract(e.Error);
            case ApiException<VoidPaymentError> e: return Extract(e.Error);
            case ApiException<RefundCapturedPaymentError> e: return Extract(e.Error);
            case ApiException<CreatePaymentTokenError> e: return Extract(e.Error);
            case ApiException<GetPaymentTokenError> e: return Extract(e.Error);
            case ApiException<DeletePaymentTokenError> e: return Extract(e.Error);
            default: return (null, null, null);
        }
    }

    private static PaymentException Classify(ApiException ex, string? name, string? message, string? debugId)
    {
        var status = (int)ex.StatusCode;
        if (ex is ResponseDeserializationException && status is >= 200 and < 300)
            return new PayPalOutcomeUnknownException("PayPal answered with an unreadable response; the outcome is unknown.", ex, status, debugId);
        if (status is 401 or 403)
            return new PaymentException(502, "PAYPAL_UNAVAILABLE", "The payment provider is unavailable.", debugId, ex);
        if (status == 429)
            return new PaymentException(503, "PAYPAL_RATE_LIMITED", "The payment provider is busy; retry shortly.", debugId, ex);
        if (status >= 500)
            return new PayPalOutcomeUnknownException("PayPal failed while processing the request; the outcome is unknown.", ex, status, debugId);
        return new PayPalRejectedException(status, name, message, debugId, ex);
    }

    public static string Minor(long minor) => $"{minor / 100}.{minor % 100:00}";

    public static bool TryMinor(string? value, out long minor)
    {
        minor = 0;
        if (!decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return false;
        var m = d * 100m;
        if (m != decimal.Truncate(m)) return false;
        minor = (long)m;
        return true;
    }
}
