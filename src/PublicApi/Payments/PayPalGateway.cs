using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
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
/// The only place that talks to PayPal. Every call goes through the paypal-server-sdk client, is bounded by a
/// total time budget, and every failure leaves as a <see cref="PaymentException"/> carrying PayPal's own
/// error name, issue codes and debug id (never request bodies, which may hold card data).
/// </summary>
public class PayPalGateway
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.CurrencyCode;

    public static string FormatAmount(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    public static decimal? ParseAmount(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    // ---- Orders -----------------------------------------------------------------------------------------

    public virtual Task<Order> CreateOrderAsync(string requestId, string invoiceId, string customId, decimal amount) =>
        Call("CreateOrder", (CreateOrderError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            InvoiceId = invoiceId,
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = FormatAmount(amount) },
                        },
                    ],
                },
            }, cancellationToken: ct));

    public virtual Task<OrderAuthorizeResponse> AuthorizeOrderAsync(string paypalOrderId, string requestId, CardRequest card) =>
        Call("AuthorizeOrder", (AuthorizeOrderError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = card },
                },
            }, cancellationToken: ct));

    public virtual Task<Order> GetOrderAsync(string paypalOrderId) =>
        Call("GetOrder", (GetOrderError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct));

    // ---- Payments ---------------------------------------------------------------------------------------

    public virtual Task<PaymentAuthorization> GetAuthorizationAsync(string authorizationId) =>
        Call("GetAuthorizedPayment", (GetAuthorizedPaymentError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct));

    public virtual Task<CapturedPayment> CaptureAsync(string authorizationId, string requestId, decimal amount) =>
        Call("CaptureAuthorizedPayment", (CaptureAuthorizedPaymentError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = FormatAmount(amount) },
                    FinalCapture = true,
                },
            }, cancellationToken: ct));

    public virtual Task<PaymentAuthorization> ReauthorizeAsync(string authorizationId, string requestId, decimal amount) =>
        Call("ReauthorizePayment", (ReauthorizePaymentError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new ReauthorizeRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = FormatAmount(amount) },
                },
            }, cancellationToken: ct));

    public virtual Task<PaymentAuthorization> VoidAsync(string authorizationId, string requestId) =>
        Call("VoidPayment", (VoidPaymentError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
            }, cancellationToken: ct));

    public virtual Task<Refund> RefundAsync(string captureId, string requestId, decimal amount, string customId) =>
        Call("RefundCapturedPayment", (RefundCapturedPaymentError e) => Info(e.TryGetError(out var x) ? x : null), ct =>
            _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = Currency, Value = FormatAmount(amount) },
                    CustomId = customId,
                },
            }, cancellationToken: ct));

    // ---- Vault ------------------------------------------------------------------------------------------

    public virtual Task<PaymentTokenResponse> CreatePaymentTokenAsync(string requestId, PaymentTokenRequestCard card, Customer customer) =>
        Call("CreatePaymentToken", (CreatePaymentTokenError e) => Info(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), ct =>
            _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    PaymentSource = new PaymentTokenRequestPaymentSource { Card = card },
                    Customer = customer,
                },
            }, cancellationToken: ct));

    public virtual Task DeletePaymentTokenAsync(string vaultId) =>
        Call<object?, DeletePaymentTokenError>("DeletePaymentToken", e => Info(e.TryGetErrorPaymentMethodTokens(out var x) ? x : null), async ct =>
        {
            await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: ct);
            return null;
        });

    // ---- Transaction search -----------------------------------------------------------------------------

    public virtual Task<SearchResponse> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page) =>
        Call<SearchResponse, PayPalServerSdk.Core.ErrorResponse.RawError>("SearchTransactions", e => null, ct =>
            _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 500,
                Page = page,
            }, cancellationToken: ct));

    // ---- plumbing ---------------------------------------------------------------------------------------

    private sealed record ErrInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static ErrInfo? Info(Error? e) => e is null ? null : new ErrInfo(e.Name, e.Message, e.DebugId,
        (e.Details ?? []).Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).ToList());

    private static ErrInfo? Info(ErrorPaymentMethodTokens? e) => e is null ? null : new ErrInfo(e.Name, e.Message, e.DebugId,
        (e.Details ?? []).Select(d => d.Issue).Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).ToList());

    private async Task<T> Call<T, TErr>(string op, Func<TErr, ErrInfo?> extract, Func<CancellationToken, Task<T>> action)
    {
        using var cts = new CancellationTokenSource(CallBudget);
        try
        {
            var result = await action(cts.Token);
            _logger.LogInformation("PayPal {Operation} succeeded", op);
            return result;
        }
        catch (ApiException<TErr> ex)
        {
            throw Translate(op, (int)ex.StatusCode, ex.Error is null ? null : extract(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
            {
                _logger.LogError(ex, "PayPal {Operation} returned a 2xx body that could not be read", op);
                throw new PaymentException(502, "paypal_unreadable_response",
                    "PayPal answered but the response could not be read; the outcome is unknown and the request can be repeated safely.", ex)
                { OutcomeUnknown = true, ProviderStatus = status };
            }
            throw Translate(op, status, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out; outcome unknown", op);
            throw new PaymentException(504, "paypal_timeout",
                "PayPal did not answer in time; the outcome is unknown and the request can be repeated safely.", ex)
            { OutcomeUnknown = true };
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} lost its connection; outcome unknown", op);
            throw new PaymentException(502, "paypal_unreachable",
                "PayPal could not be reached or the connection dropped; the outcome is unknown and the request can be repeated safely.", ex)
            { OutcomeUnknown = true };
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex.InnerException ?? ex, "PayPal {Operation} failed while obtaining an access token", op);
            // Nothing was sent to the operation itself, so a repeat is always safe.
            throw ex.InnerException is SdkConnectionException
                ? new PaymentException(502, "paypal_unreachable", "PayPal could not be reached to obtain an access token; nothing was sent and the request can be repeated.", ex)
                : new PaymentException(502, "paypal_auth_failed", "The payment processor rejected the merchant credentials.", ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new PaymentException(504, "paypal_timeout",
                "The PayPal call exceeded its time budget; the outcome is unknown and the request can be repeated safely.")
            { OutcomeUnknown = true };
        }
    }

    private PaymentException Translate(string op, int providerStatus, ErrInfo? info, Exception inner)
    {
        var issues = info?.Issues ?? [];
        _logger.LogWarning("PayPal {Operation} failed: status {Status} name {Name} issues {Issues} debug_id {DebugId}",
            op, providerStatus, info?.Name, string.Join(",", issues), info?.DebugId);

        var detail = info is null ? $"PayPal answered {providerStatus}." :
            $"PayPal rejected the request ({info.Name}{(issues.Count > 0 ? ": " + string.Join(", ", issues) : "")}{(string.IsNullOrEmpty(info.Message) ? "" : " - " + info.Message)}).";

        int status = providerStatus switch
        {
            401 or 403 => 502,
            429 => 503,
            404 => 404,
            409 => 409,
            400 or 422 => issues.Any(i => i.Contains("DECLINED", StringComparison.OrdinalIgnoreCase)
                                          || i.Contains("INSUFFICIENT", StringComparison.OrdinalIgnoreCase)) ? 402 : 422,
            >= 500 => 502,
            _ => 502,
        };
        var code = (info?.Name ?? "paypal_error").ToLowerInvariant();
        return new PaymentException(status, code, detail, inner)
        {
            ProviderStatus = providerStatus,
            DebugId = info?.DebugId,
            Issues = issues,
            OutcomeUnknown = providerStatus >= 500,
        };
    }
}
