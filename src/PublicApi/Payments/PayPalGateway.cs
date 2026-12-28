using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only class that talks to PayPal. Every call is bounded as a whole, uses the operation's own
/// request-id member as the idempotency key, and fails with <see cref="PayPalException"/>.
/// </summary>
public class PayPalGateway
{
    private const string Representation = "return=representation";
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _logger = logger;
        Currency = options.Value.Currency!.Trim().ToUpperInvariant();
    }

    public string Currency { get; }

    public static string Format(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    public Money ToMoney(decimal amount) => new() { CurrencyCode = Currency, Value = Format(amount) };
    public static decimal? Parse(Money? money) =>
        money?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    // ---- Orders ---------------------------------------------------------------------------------------

    public Task<Order> CreateOrder(string requestId, string customId, decimal amount, CancellationToken ct) =>
        Run("create order", (CreateOrderError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Orders.CreateOrder(new CreateOrderRequest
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
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Format(amount) },
                            CustomId = customId,
                        },
                    },
                },
            }, null, t));

    public Task<OrderAuthorizeResponse> AuthorizeOrder(string paypalOrderId, string requestId, CardRequest card, CancellationToken ct) =>
        Run("authorize order", (AuthorizeOrderError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card } },
            }, null, t));

    public Task<Order> GetOrder(string paypalOrderId, CancellationToken ct) =>
        Run("get order", (GetOrderError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, null, t));

    // ---- Payments -------------------------------------------------------------------------------------

    public Task<PaymentAuthorization> GetAuthorization(string authorizationId, CancellationToken ct) =>
        Run("get authorization", (GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, null, t));

    public Task<CapturedPayment> Capture(string authorizationId, string requestId, decimal amount, CancellationToken ct) =>
        Run("capture", (CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest { Amount = ToMoney(amount), FinalCapture = true },
            }, null, t));

    public Task<CapturedPayment> GetCapture(string captureId, CancellationToken ct) =>
        Run("get capture", (GetCapturedPaymentError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, null, t));

    public Task<PaymentAuthorization> Reauthorize(string authorizationId, string requestId, decimal amount, CancellationToken ct) =>
        Run("reauthorize", (ReauthorizePaymentError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = ToMoney(amount) },
            }, null, t));

    public Task<PaymentAuthorization> Void(string authorizationId, string requestId, CancellationToken ct) =>
        Run("void authorization", (VoidPaymentError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
            }, null, t));

    public Task<Refund> Refund(string captureId, string requestId, string customId, decimal amount, CancellationToken ct) =>
        Run("refund", (RefundCapturedPaymentError e) => e.TryGetError(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = ToMoney(amount), CustomId = customId },
            }, null, t));

    // ---- Vault ----------------------------------------------------------------------------------------

    public Task<PaymentTokenResponse> CreatePaymentToken(string customerId, string requestId, PaymentTokenRequestCard card, CancellationToken ct) =>
        Run("save card", (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Fault.From(x) : null, ct, (t) =>
            _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { Id = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource { Card = card },
                },
            }, null, t));

    public Task DeletePaymentToken(string vaultId, CancellationToken ct) =>
        Run("remove saved card", (DeletePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Fault.From(x) : null, ct, async (t) =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, null, t);
            return true;
        });

    // ---- Reporting ------------------------------------------------------------------------------------

    public Task<SearchResponse> SearchTransactions(string start, string end, int page, int pageSize, CancellationToken ct) =>
        Run<SearchResponse, RawError>("transaction search", null, ct, (t) =>
            _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start,
                EndDate = end,
                Page = page,
                PageSize = pageSize,
            }, null, t));

    // ---- plumbing -------------------------------------------------------------------------------------

    private sealed record Fault(string Name, string Message, string? DebugId, string? Issue, string? Where = null)
    {
        public static Fault? From(Error? e) => e is null ? null : new(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue, string.Join("; ", e.Details?.Select(d => $"{d.Field}:{d.Issue}:{d.Description}") ?? Array.Empty<string>()));
        public static Fault? From(ErrorPaymentMethodTokens? e) => e is null ? null : new(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue, string.Join("; ", e.Details?.Select(d => $"{d.Field}:{d.Issue}:{d.Description}") ?? Array.Empty<string>()));
    }

    private Task<T> Run<T, TErr>(string what, Func<TErr, Fault?>? read, CancellationToken ct, Func<CancellationToken, Task<T>> call)
        where TErr : class
        => RunCore(what, read, ct, call);

    private async Task<T> RunCore<T, TErr>(string what, Func<TErr, Fault?>? read, CancellationToken ct, Func<CancellationToken, Task<T>> call)
        where TErr : class
    {
        // The call is bounded as a whole; the caller's token only bounds waiting for a turn, never a write that
        // may already be with PayPal (a hang-up must not cut it short).
        using var cts = new CancellationTokenSource(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TErr> ex)
        {
            var fault = read?.Invoke(ex.Error);
            int status = (int)ex.StatusCode;
            _logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
                "PayPal {What} failed: HTTP {Status} {Name} {Issue} debug_id={DebugId} details={Where}", what, status, fault?.Name, fault?.Issue, fault?.DebugId, fault?.Where);
            throw new PayPalException(fault?.Message ?? $"HTTP {status}", status, fault?.Issue ?? fault?.Name, fault?.DebugId, inner: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            int status = (int)ex.StatusCode;
            _logger.LogError(ex, "PayPal {What} returned an unreadable body: HTTP {Status}", what, status);
            throw new PayPalException("PayPal returned a response that could not be processed.", status,
                outcomeUnknown: status is >= 200 and < 300, inner: ex);
        }
        catch (ApiException ex)
        {
            int status = (int)ex.StatusCode;
            _logger.LogWarning("PayPal {What} failed: HTTP {Status}", what, status);
            throw new PayPalException($"HTTP {status}", status, inner: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("PayPal {What} timed out", what);
            throw new PayPalException("PayPal did not answer in time.", null, outcomeUnknown: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("PayPal {What} unreachable: {Reason}", what, ex.InnerException?.GetType().Name);
            throw new PayPalException("PayPal could not be reached.", null, outcomeUnknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were refused or are missing");
            throw new PayPalException("PayPal credentials are not accepted.", 401, inner: ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _logger.LogError("PayPal {What} exceeded the call budget", what);
            throw new PayPalException("PayPal did not answer in time.", null, outcomeUnknown: true);
        }
    }
}
