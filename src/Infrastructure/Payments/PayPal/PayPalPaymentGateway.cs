using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;
using M = PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

/// <summary>
/// <see cref="IPaymentGateway"/> on the PayPal Server SDK.
///
/// Error boundary: every SDK failure becomes a <see cref="PaymentGatewayException"/> carrying only caller-safe
/// data (PayPal's error name, message, issue codes and debug id — never request values). Writes whose outcome
/// is ambiguous (no response, timeout, PayPal 5xx, unreadable 2xx) are settled here, before returning: replayed
/// with the same PayPal-Request-Id or re-read; only when that also fails does a
/// <see cref="PaymentOutcomeUnknownException"/> reach the caller.
/// </summary>
public sealed class PayPalPaymentGateway : IPaymentGateway
{
    private const string PreferRepresentation = "return=representation";

    /// <summary>Upper bound of one gateway call (token fetch, attempts and backoff included).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    /// <summary>Attempts for a write PayPal answers 409 (a concurrent request on the same resource) — never processed, safe to resend.</summary>
    private const int ConflictRetries = 4;

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalPaymentGateway> _logger;

    public PayPalPaymentGateway(PayPalServerSdkClient client, ILogger<PayPalPaymentGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>The SearchTransactions request docs give 31 days as the maximum range; stay a day inside it.</summary>
    public TimeSpan MaxSearchWindow => TimeSpan.FromDays(30);

    /// <summary>SearchTransactions page_size maximum (request record: 1..500).</summary>
    public int MaxSearchPageSize => 500;

    // ------------------------------------------------------------------ authorize

    public async Task<GatewayAuthorizeResult> AuthorizeAsync(GatewayAuthorizeRequest request, CancellationToken cancellationToken)
    {
        M.Order order = request.ExistingPayPalOrderId is { } existingId
            ? await GetOrderAsync(existingId, isSettling: true, cancellationToken)
            : await CreateOrderAsync(request, cancellationToken);

        var orderId = order.Id ?? throw new PaymentGatewayException(PaymentGatewayErrorKind.InvalidResponse, "PayPal did not return an order id.");
        if (order.Status == OrderStatus.PayerActionRequired)
            return Result(orderId, order.Status, GatewayAuthorizationOutcome.PayerActionRequired, null, order.PaymentSource?.Card, "PayPal requires payer action.");

        var authorization = LatestAuthorization(order.PurchaseUnits);
        if (authorization is not null)
            return Evaluate(orderId, order.Status, authorization, order.PaymentSource?.Card);

        if (order.Status != OrderStatus.Created && order.Status != OrderStatus.Approved)
        {
            return Result(orderId, order.Status, GatewayAuthorizationOutcome.Declined, null, order.PaymentSource?.Card,
                $"PayPal returned order status {order.Status?.Value ?? "unknown"} without an authorization.");
        }

        var authorized = await AuthorizeOrderAsync(orderId, $"{request.RequestIdPrefix}-authorize", cancellationToken);
        if (authorized.Status == OrderStatus.PayerActionRequired)
            return Result(orderId, authorized.Status, GatewayAuthorizationOutcome.PayerActionRequired, null, authorized.Card, "PayPal requires payer action.");

        return authorized.Authorization is null
            ? Result(orderId, authorized.Status, GatewayAuthorizationOutcome.Declined, null, authorized.Card,
                $"PayPal did not return an authorization (order status {authorized.Status?.Value ?? "unknown"}).")
            : Evaluate(orderId, authorized.Status, authorized.Authorization, authorized.Card);
    }

    private Task<M.Order> CreateOrderAsync(GatewayAuthorizeRequest request, CancellationToken ct)
    {
        M.CardRequest card = request.VaultId is not null
            ? new M.CardRequest { VaultId = request.VaultId }
            : new M.CardRequest
            {
                Name = request.Card!.Name,
                Number = request.Card.Number,
                Expiry = request.Card.Expiry,
                SecurityCode = request.Card.SecurityCode,
                BillingAddress = ToAddress(request.Card.BillingAddress),
            };

        var sdkRequest = new CreateOrderRequest
        {
            PayPalRequestId = $"{request.RequestIdPrefix}-create",
            Prefer = PreferRepresentation,
            Body = new M.OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new M.PurchaseUnitRequest
                    {
                        Amount = new M.AmountWithBreakdown
                        {
                            CurrencyCode = request.Currency,
                            Value = MoneyFormat.Format(request.Amount, request.Currency),
                        },
                        InvoiceId = request.InvoiceId,
                        CustomId = request.CustomId,
                        Description = $"eShopOnWeb order {request.CustomId}",
                    },
                ],
                PaymentSource = new M.PaymentSource { Card = card },
            },
        };

        // Replaying the same PayPal-Request-Id returns the order the first call created instead of creating another.
        return WriteAsync("CreateOrder", t => SendCreateOrder(sdkRequest, t), t => SendCreateOrder(sdkRequest, t), knownOrderId: null, ct);
    }

    private async Task<M.Order> SendCreateOrder(CreateOrderRequest request, CancellationToken t)
    {
        try { return await _client.Orders.CreateOrder(request, cancellationToken: t); }
        catch (ApiException<CreateOrderError> ex)
        {
            throw ex.Error.Match(
                onError: e => FromError("CreateOrder", ex.StatusCode, e, isWrite: true),
                otherwise: _ => FromStatus("CreateOrder", ex.StatusCode, isWrite: true));
        }
    }

    private sealed record AuthorizeOutcome(OrderStatus? Status, M.AuthorizationWithAdditionalData? Authorization, M.CardResponse? Card);

    private Task<AuthorizeOutcome> AuthorizeOrderAsync(string payPalOrderId, string requestId, CancellationToken ct)
    {
        var sdkRequest = new AuthorizeOrderRequest { Id = payPalOrderId, PayPalRequestId = requestId, Prefer = PreferRepresentation };
        return WriteAsync("AuthorizeOrder",
            async t =>
            {
                try
                {
                    var response = await _client.Orders.AuthorizeOrder(sdkRequest, cancellationToken: t);
                    return new AuthorizeOutcome(response.Status, LatestAuthorization(response.PurchaseUnits), response.PaymentSource?.Card);
                }
                catch (ApiException<AuthorizeOrderError> ex)
                {
                    throw ex.Error.Match(
                        onError: e => FromError("AuthorizeOrder", ex.StatusCode, e, isWrite: true),
                        otherwise: _ => FromStatus("AuthorizeOrder", ex.StatusCode, isWrite: true));
                }
            },
            // Settle by re-reading the order: an authorization present there is the one this call placed.
            async t =>
            {
                var order = await GetOrderAsync(payPalOrderId, isSettling: true, t);
                var authorization = LatestAuthorization(order.PurchaseUnits);
                if (authorization is null && order.Status != OrderStatus.PayerActionRequired)
                    throw new PaymentOutcomeUnknownException("PayPal has no authorization on the order yet.", payPalOrderId);
                return new AuthorizeOutcome(order.Status, authorization, order.PaymentSource?.Card);
            },
            knownOrderId: payPalOrderId, ct);
    }

    private async Task<M.Order> GetOrderAsync(string payPalOrderId, bool isSettling, CancellationToken ct)
    {
        var request = new GetOrderRequest { Id = payPalOrderId };
        return await ReadAsync("GetOrder", async t =>
        {
            try { return await _client.Orders.GetOrder(request, cancellationToken: t); }
            catch (ApiException<GetOrderError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("GetOrder", ex.StatusCode, e, isWrite: false),
                    otherwise: _ => FromStatus("GetOrder", ex.StatusCode, isWrite: false));
            }
        }, ct);
    }

    private static GatewayAuthorizeResult Evaluate(string orderId, OrderStatus? orderStatus, M.AuthorizationWithAdditionalData authorization, M.CardResponse? card)
    {
        var mapped = Map(authorization);
        var outcome = authorization.Status == AuthorizationStatus.Created || authorization.Status == AuthorizationStatus.PartiallyCaptured
            ? GatewayAuthorizationOutcome.Authorized
            : authorization.Status == AuthorizationStatus.Pending
                ? GatewayAuthorizationOutcome.PendingReview
                : GatewayAuthorizationOutcome.Declined;
        var detail = outcome == GatewayAuthorizationOutcome.Declined
            ? $"PayPal did not place the hold (authorization status {mapped.Status})."
            : null;
        return Result(orderId, orderStatus, outcome, outcome == GatewayAuthorizationOutcome.Declined ? null : mapped, card, detail);
    }

    private static GatewayAuthorizeResult Result(string orderId, OrderStatus? status, GatewayAuthorizationOutcome outcome,
        GatewayAuthorization? authorization, M.CardResponse? card, string? detail) =>
        new(orderId, status?.Value, outcome, authorization, card?.Brand?.Value, card?.LastDigits, detail);

    private static M.AuthorizationWithAdditionalData? LatestAuthorization(IReadOnlyList<M.PurchaseUnit>? units) =>
        units?.FirstOrDefault()?.Payments?.Authorizations?.LastOrDefault(a => a is not null && a.Id is not null);

    // ------------------------------------------------------------------ authorization lifecycle

    public Task<GatewayAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        var request = new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId };
        return ReadAsync("GetAuthorizedPayment", async t =>
        {
            try { return Map(await _client.Payments.GetAuthorizedPayment(request, cancellationToken: t)); }
            catch (ApiException<GetAuthorizedPaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("GetAuthorizedPayment", ex.StatusCode, e, isWrite: false),
                    onNoContent: _ => FromStatus("GetAuthorizedPayment", ex.StatusCode, isWrite: false),
                    otherwise: _ => FromStatus("GetAuthorizedPayment", ex.StatusCode, isWrite: false));
            }
        }, cancellationToken);
    }

    public Task<GatewayAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken)
    {
        var request = new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = PreferRepresentation,
            Body = new M.ReauthorizeRequest { Amount = Money(amount, currency) },
        };
        async Task<GatewayAuthorization> Send(CancellationToken t)
        {
            try { return Map(await _client.Payments.ReauthorizePayment(request, cancellationToken: t)); }
            catch (ApiException<ReauthorizePaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("ReauthorizePayment", ex.StatusCode, e, isWrite: true),
                    onNoContent: _ => FromStatus("ReauthorizePayment", ex.StatusCode, isWrite: true),
                    otherwise: _ => FromStatus("ReauthorizePayment", ex.StatusCode, isWrite: true));
            }
        }
        return WriteAsync("ReauthorizePayment", Send, Send, knownOrderId: null, cancellationToken);
    }

    public Task<GatewayCapture> CaptureAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = PreferRepresentation,
            Body = new M.CaptureRequest
            {
                Amount = Money(amount, currency),
                FinalCapture = true,
            },
        };
        async Task<GatewayCapture> Send(CancellationToken t)
        {
            try
            {
                var capture = await _client.Payments.CaptureAuthorizedPayment(request, cancellationToken: t);
                return Map(capture, currency);
            }
            catch (ApiException<CaptureAuthorizedPaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("CaptureAuthorizedPayment", ex.StatusCode, e, isWrite: true),
                    onNoContent: _ => FromStatus("CaptureAuthorizedPayment", ex.StatusCode, isWrite: true),
                    otherwise: _ => FromStatus("CaptureAuthorizedPayment", ex.StatusCode, isWrite: true));
            }
        }
        // Replay with the same PayPal-Request-Id (kept by PayPal for 45 days) returns the original capture.
        return WriteAsync("CaptureAuthorizedPayment", Send, Send, knownOrderId: null, cancellationToken);
    }

    public Task<GatewayAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        var request = new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId, Prefer = PreferRepresentation };
        return WriteAsync("VoidPayment",
            async t =>
            {
                try
                {
                    var voided = await _client.Payments.VoidPayment(request, cancellationToken: t);
                    return voided?.Id is null ? await GetAuthorizationAsync(authorizationId, t) : Map(voided);
                }
                catch (ApiException<VoidPaymentError> ex)
                {
                    throw ex.Error.Match(
                        onError: e => FromError("VoidPayment", ex.StatusCode, e, isWrite: true),
                        onNoContent: _ => FromStatus("VoidPayment", ex.StatusCode, isWrite: true),
                        otherwise: _ => FromStatus("VoidPayment", ex.StatusCode, isWrite: true));
                }
            },
            // Settle by reading the authorization: VOIDED means the release happened.
            async t =>
            {
                var state = await GetAuthorizationAsync(authorizationId, t);
                if (!state.IsVoided) throw new PaymentOutcomeUnknownException($"PayPal still reports authorization {authorizationId} as {state.Status}.");
                return state;
            },
            knownOrderId: null, cancellationToken);
    }

    // ------------------------------------------------------------------ refunds

    public Task<GatewayRefund> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId, CancellationToken cancellationToken)
    {
        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = PreferRepresentation,
            Body = new M.RefundRequest
            {
                Amount = Money(amount, currency),
                CustomId = customId,
            },
        };
        async Task<GatewayRefund> Send(CancellationToken t)
        {
            try
            {
                var refund = await _client.Payments.RefundCapturedPayment(request, cancellationToken: t);
                var id = refund.Id ?? throw new PaymentGatewayException(PaymentGatewayErrorKind.InvalidResponse, "PayPal did not return a refund id.");
                return new GatewayRefund(id, refund.Status?.Value ?? "UNKNOWN", MoneyFormat.Parse(refund.Amount?.Value));
            }
            catch (ApiException<RefundCapturedPaymentError> ex)
            {
                throw ex.Error.Match(
                    onError: e => FromError("RefundCapturedPayment", ex.StatusCode, e, isWrite: true),
                    onNoContent: _ => FromStatus("RefundCapturedPayment", ex.StatusCode, isWrite: true),
                    otherwise: _ => FromStatus("RefundCapturedPayment", ex.StatusCode, isWrite: true));
            }
        }
        // Replay with the same PayPal-Request-Id (kept 45 days) returns the original refund, never a second one.
        return WriteAsync("RefundCapturedPayment", Send, Send, knownOrderId: null, cancellationToken);
    }

    // ------------------------------------------------------------------ vault

    public Task<GatewayVaultedCard> VaultCardAsync(CardDetails card, string? payPalCustomerId, string merchantCustomerReference, string requestId, CancellationToken cancellationToken)
    {
        var request = new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new M.PaymentTokenRequest
            {
                PaymentSource = new M.PaymentTokenRequestPaymentSource
                {
                    Card = new M.PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = ToAddress(card.BillingAddress),
                    },
                },
                Customer = payPalCustomerId is not null
                    ? new M.Customer { Id = payPalCustomerId }
                    : new M.Customer { MerchantCustomerId = merchantCustomerReference },
            },
        };
        async Task<GatewayVaultedCard> Send(CancellationToken t)
        {
            try
            {
                var token = await _client.Vault.CreatePaymentToken(request, cancellationToken: t);
                var id = token.Id ?? throw new PaymentGatewayException(PaymentGatewayErrorKind.InvalidResponse, "PayPal did not return a vault id.");
                var vaulted = token.PaymentSource?.Card;
                return new GatewayVaultedCard(id, token.Customer?.Id, vaulted?.Brand?.Value, vaulted?.LastDigits, vaulted?.Expiry);
            }
            catch (ApiException<CreatePaymentTokenError> ex)
            {
                throw ex.Error.Match(
                    onErrorPaymentMethodTokens: e => FromVaultError("CreatePaymentToken", ex.StatusCode, e, isWrite: true),
                    otherwise: _ => FromStatus("CreatePaymentToken", ex.StatusCode, isWrite: true));
            }
        }
        // Replaying the same PayPal-Request-Id (kept 3 hours) returns the token the first call created.
        return WriteAsync("CreatePaymentToken", Send, Send, knownOrderId: null, cancellationToken);
    }

    public Task DeleteVaultedCardAsync(string vaultId, CancellationToken cancellationToken)
    {
        var request = new DeletePaymentTokenRequest { Id = vaultId };
        return WriteAsync<bool>("DeletePaymentToken",
            async t =>
            {
                try
                {
                    await _client.Vault.DeletePaymentToken(request, cancellationToken: t);
                    return true;
                }
                catch (ApiException<DeletePaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return true; // already gone
                }
                catch (ApiException<DeletePaymentTokenError> ex)
                {
                    throw ex.Error.Match(
                        onErrorPaymentMethodTokens: e => FromVaultError("DeletePaymentToken", ex.StatusCode, e, isWrite: true),
                        otherwise: _ => FromStatus("DeletePaymentToken", ex.StatusCode, isWrite: true));
                }
            },
            // Settle by looking the token up: a 404 means the deletion happened.
            async t =>
            {
                try
                {
                    await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, cancellationToken: t);
                }
                catch (ApiException<GetPaymentTokenError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return true;
                }
                catch (ApiException<GetPaymentTokenError> ex)
                {
                    throw ex.Error.Match(
                        onErrorPaymentMethodTokens: e => FromVaultError("GetPaymentToken", ex.StatusCode, e, isWrite: false),
                        otherwise: _ => FromStatus("GetPaymentToken", ex.StatusCode, isWrite: false));
                }
                throw new PaymentOutcomeUnknownException("PayPal still has the vaulted card.");
            },
            knownOrderId: null, cancellationToken);
    }

    // ------------------------------------------------------------------ reporting

    public Task<GatewayTransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken cancellationToken)
    {
        var request = new SearchTransactionsRequest
        {
            StartDate = Rfc3339(start),
            EndDate = Rfc3339(end),
            Page = page,
            PageSize = pageSize,
            Fields = "transaction_info",
        };
        return ReadAsync("SearchTransactions", async t =>
        {
            try
            {
                var response = await _client.TransactionSearch.SearchTransactions(request, cancellationToken: t);
                var items = (response.TransactionDetails ?? Array.Empty<M.TransactionDetails>())
                    .Select(d => d?.TransactionInfo)
                    .Where(i => i is not null)
                    .Select(i => new GatewayTransaction(
                        i!.TransactionId,
                        i.PaypalReferenceId,
                        i.PaypalReferenceIdType?.Value,
                        i.TransactionEventCode,
                        i.TransactionStatus,
                        ParseTime(i.TransactionInitiationDate),
                        MoneyFormat.Parse(i.TransactionAmount?.Value),
                        i.TransactionAmount?.CurrencyCode,
                        MoneyFormat.Parse(i.FeeAmount?.Value),
                        i.InvoiceId,
                        i.CustomField))
                    .ToList();
                return new GatewayTransactionPage(items, response.Page ?? page, response.TotalPages, response.TotalItems, ParseTime(response.LastRefreshedDatetime));
            }
            catch (ApiException<RawError> ex)
            {
                // Case B: no typed body. PayPal's error envelope is usually JSON; read what we can, never fail on it.
                string? name = null, debugId = null, message = null;
                try
                {
                    var body = ex.Error.ReadAsJson<M.Error>();
                    name = body?.Name;
                    debugId = body?.DebugId;
                    message = body?.Message;
                }
                catch (Exception)
                {
                    // not JSON / not PayPal's envelope
                }
                throw Classify("SearchTransactions", ex.StatusCode, isWrite: false,
                    message ?? $"PayPal transaction search failed with HTTP {(int)ex.StatusCode}.", name, debugId, Array.Empty<string>());
            }
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ call plumbing

    /// <summary>
    /// Runs a write. When its outcome is ambiguous, settles it here — <paramref name="settle"/> replays the same
    /// request (same PayPal-Request-Id) or re-reads PayPal — before giving up with <see cref="PaymentOutcomeUnknownException"/>.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<CancellationToken, Task<T>> send, Func<CancellationToken, Task<T>> settle,
        string? knownOrderId, CancellationToken ct)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await BoundedAsync(operation, isWrite: true, send, ct);
                }
                catch (PaymentGatewayException conflict) when (conflict.ProviderStatusCode == 409 && attempt < ConflictRetries)
                {
                    // 409: PayPal did not process this call because another request on the same resource is still
                    // in flight (e.g. two refunds of one capture). Resending under the same PayPal-Request-Id is safe.
                    _logger.LogInformation("PayPal {Operation}: resource busy (attempt {Attempt}); retrying", operation, attempt);
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }
        }
        catch (PaymentOutcomeUnknownException first)
        {
            _logger.LogWarning("PayPal {Operation}: outcome unknown ({Reason}); settling it", operation, first.Message);
            try
            {
                var settled = await BoundedAsync(operation + ":settle", isWrite: true, settle, ct);
                _logger.LogInformation("PayPal {Operation}: outcome settled", operation);
                return settled;
            }
            catch (PaymentGatewayException again) when (again.Kind is PaymentGatewayErrorKind.OutcomeUnknown
                                                         or PaymentGatewayErrorKind.ProviderUnavailable
                                                         or PaymentGatewayErrorKind.RateLimited
                                                         or PaymentGatewayErrorKind.InvalidResponse)
            {
                _logger.LogWarning("PayPal {Operation}: outcome still unknown after settling ({Reason})", operation, again.Message);
                throw new PaymentOutcomeUnknownException(
                    $"PayPal did not confirm the {operation} call, and it could not be settled yet.",
                    (again as PaymentOutcomeUnknownException)?.KnownPayPalOrderId ?? knownOrderId, again);
            }
        }
    }

    private Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> send, CancellationToken ct) =>
        BoundedAsync(operation, isWrite: false, send, ct);

    /// <summary>
    /// One home for the total time budget and for every SDK failure that is not an operation's typed error.
    /// </summary>
    private async Task<T> BoundedAsync<T>(string operation, bool isWrite, Func<CancellationToken, Task<T>> send, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CallBudget);
        try
        {
            return await send(budget.Token);
        }
        catch (PaymentGatewayException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            var success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError(ex, "PayPal {Operation}: unreadable response (HTTP {Status}, expected {Type})", operation, (int)ex.StatusCode, ex.TargetType.Name);
            if (success && isWrite)
                throw new PaymentOutcomeUnknownException($"PayPal accepted the {operation} call but its response could not be read.", inner: ex);
            if (success)
                throw new PaymentGatewayException(PaymentGatewayErrorKind.InvalidResponse, "PayPal returned a response that could not be processed.", (int)ex.StatusCode, inner: ex);
            // An error status whose body did not match: the request was refused, only the detail was lost.
            throw Classify(operation, ex.StatusCode, isWrite, $"PayPal refused the request (HTTP {(int)ex.StatusCode}).", null, null, Array.Empty<string>(), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation}: no response within {Timeout}", operation, ex.Timeout);
            throw isWrite
                ? new PaymentOutcomeUnknownException($"PayPal did not answer the {operation} call in time.", inner: ex)
                : new PaymentGatewayException(PaymentGatewayErrorKind.ProviderUnavailable, "PayPal did not answer in time; try again.", inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "PayPal {Operation}: connection failed", operation);
            throw isWrite
                ? new PaymentOutcomeUnknownException($"The connection to PayPal failed during the {operation} call.", inner: ex)
                : new PaymentGatewayException(PaymentGatewayErrorKind.ProviderUnavailable, "PayPal is unreachable; try again.", inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            // Our credentials (token request refused, or missing): an operator problem, nothing was sent.
            _logger.LogError(ex.InnerException ?? ex, "PayPal {Operation}: authentication with PayPal failed", operation);
            throw new PaymentGatewayException(PaymentGatewayErrorKind.ProviderAuthentication,
                "The shop could not authenticate with PayPal. Check the PayPal:ClientId / PayPal:ClientSecret configuration.", inner: ex);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("PayPal {Operation}: exceeded the {Budget} call budget", operation, CallBudget);
            throw isWrite
                ? new PaymentOutcomeUnknownException($"PayPal did not complete the {operation} call within {CallBudget.TotalSeconds:0} s.", inner: ex)
                : new PaymentGatewayException(PaymentGatewayErrorKind.ProviderUnavailable, "PayPal did not answer in time; try again.", inner: ex);
        }
    }

    private PaymentGatewayException FromError(string operation, HttpStatusCode status, M.Error error, bool isWrite)
    {
        var issues = error.Details?.Where(d => d is not null).Select(d => d.Issue).ToList() ?? new List<string>();
        var described = error.Details?.Where(d => d is not null)
            .Select(d => d.Description is null ? d.Issue : $"{d.Issue}: {d.Description}")
            .ToList() ?? new List<string>();
        var message = described.Count > 0 ? $"{error.Message} ({string.Join("; ", described)})" : error.Message;
        return Classify(operation, status, isWrite, message, error.Name, error.DebugId, issues);
    }

    private PaymentGatewayException FromVaultError(string operation, HttpStatusCode status, M.ErrorPaymentMethodTokens error, bool isWrite)
    {
        var issues = error.Details?.Where(d => d is not null).Select(d => d.Issue).ToList() ?? new List<string>();
        var described = error.Details?.Where(d => d is not null)
            .Select(d => d.Description is null ? d.Issue : $"{d.Issue}: {d.Description}")
            .ToList() ?? new List<string>();
        var message = described.Count > 0 ? $"{error.Message} ({string.Join("; ", described)})" : error.Message;
        return Classify(operation, status, isWrite, message, error.Name, error.DebugId, issues);
    }

    private PaymentGatewayException FromStatus(string operation, HttpStatusCode status, bool isWrite) =>
        Classify(operation, status, isWrite, $"PayPal answered HTTP {(int)status}.", null, null, Array.Empty<string>());

    private PaymentGatewayException Classify(string operation, HttpStatusCode status, bool isWrite, string message,
        string? name, string? debugId, IReadOnlyList<string> issues, Exception? inner = null)
    {
        var code = (int)status;
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} issues [{Issues}] debug id {DebugId}",
            operation, code, name ?? "-", string.Join(",", issues), debugId ?? "-");

        if (code >= 500 && isWrite)
            return new PaymentOutcomeUnknownException($"PayPal failed while processing the {operation} call (HTTP {code}).", inner: inner);

        var kind = code switch
        {
            401 or 403 => PaymentGatewayErrorKind.ProviderAuthentication,
            404 => PaymentGatewayErrorKind.NotFound,
            429 => PaymentGatewayErrorKind.RateLimited,
            >= 500 => PaymentGatewayErrorKind.ProviderUnavailable,
            _ => PaymentGatewayErrorKind.Rejected,
        };
        return new PaymentGatewayException(kind, message, code, name, debugId, issues, inner);
    }

    // ------------------------------------------------------------------ mapping

    private static M.Money Money(decimal amount, string currency) =>
        new() { CurrencyCode = currency, Value = MoneyFormat.Format(amount, currency) };

    private static M.Address? ToAddress(BillingAddress? address) => address is null
        ? null
        : new M.Address
        {
            CountryCode = address.CountryCode,
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea2 = address.City,
            AdminArea1 = address.State,
            PostalCode = address.PostalCode,
        };

    private static GatewayAuthorization Map(M.AuthorizationWithAdditionalData a) =>
        new(a.Id!, a.Status?.Value ?? "UNKNOWN", MoneyFormat.Parse(a.Amount?.Value), a.Amount?.CurrencyCode, ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));

    private static GatewayAuthorization Map(M.PaymentAuthorization a) =>
        new(a.Id ?? throw new PaymentGatewayException(PaymentGatewayErrorKind.InvalidResponse, "PayPal did not return an authorization id."),
            a.Status?.Value ?? "UNKNOWN", MoneyFormat.Parse(a.Amount?.Value), a.Amount?.CurrencyCode, ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));

    private static GatewayCapture Map(M.CapturedPayment c, string currency)
    {
        var id = c.Id ?? throw new PaymentGatewayException(PaymentGatewayErrorKind.InvalidResponse, "PayPal did not return a capture id.");
        var breakdown = c.SellerReceivableBreakdown;
        var amount = MoneyFormat.Parse(c.Amount?.Value) ?? MoneyFormat.Parse(breakdown?.GrossAmount?.Value)
            ?? throw new PaymentGatewayException(PaymentGatewayErrorKind.InvalidResponse, "PayPal did not return the captured amount.");
        return new GatewayCapture(id, c.Status?.Value ?? "UNKNOWN", amount, c.Amount?.CurrencyCode ?? currency,
            MoneyFormat.Parse(breakdown?.PaypalFee?.Value), MoneyFormat.Parse(breakdown?.NetAmount?.Value), ParseTime(c.CreateTime));
    }

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Rfc3339(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
