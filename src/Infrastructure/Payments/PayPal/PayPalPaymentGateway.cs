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
using Sdk = PayPalServerSdk.Models;
using SdkEnums = PayPalServerSdk.Models.Enums;
using OrdersRequests = PayPalServerSdk.Requests.Orders;
using PaymentsRequests = PayPalServerSdk.Requests.Payments;
using VaultRequests = PayPalServerSdk.Requests.Vault;
using SearchRequests = PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

/// <summary>
/// <see cref="IPaymentGateway"/> over the PayPal Server SDK (Orders v2, Payments v2, Vault v3, Transaction Search v1).
///
/// Every write sends a deterministic <c>PayPal-Request-Id</c> (PayPal's idempotency key) supplied by the caller. A
/// write whose answer was lost (connection failure, timeout, 5xx, unreadable 2xx) is replayed once with the same id;
/// if that is still inconclusive the outcome is reported as <see cref="PaymentErrorCode.OutcomeUnknown"/> so the
/// caller records it and replays later. Card data travels only in request bodies, which are never logged.
/// </summary>
public sealed class PayPalPaymentGateway : IPaymentGateway
{
    private const string PreferRepresentation = "return=representation";
    private static readonly TimeSpan SearchRange = TimeSpan.FromDays(31);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalPaymentGateway> _logger;

    public PayPalPaymentGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalPaymentGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
        Currency = settings.Currency!.Trim().ToUpperInvariant();
    }

    public string Currency { get; }

    public TimeSpan MaxSearchRange => SearchRange;

    private TimeSpan ReadBudget => TimeSpan.FromSeconds(_settings.ReadBudgetSeconds);

    // Two attempts (original + one replay) plus room for an OAuth token fetch.
    private TimeSpan WriteBudget => TimeSpan.FromSeconds(_settings.AttemptTimeoutSeconds * 3 + 5);

    // ------------------------------------------------------------------ authorize

    public async Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken)
    {
        var card = command.SavedCardToken is not null
            ? new Sdk.CardRequest { VaultId = command.SavedCardToken }
            : new Sdk.CardRequest
            {
                Number = command.Card!.Number,
                Expiry = command.Card.Expiry,
                SecurityCode = command.Card.SecurityCode,
                Name = command.Card.Name,
                BillingAddress = MapAddress(command.Card.BillingAddress),
            };

        var body = new Sdk.OrderRequest
        {
            Intent = SdkEnums.CheckoutPaymentIntent.Authorize,
            PurchaseUnits =
            [
                new Sdk.PurchaseUnitRequest
                {
                    ReferenceId = $"eshop-order-{command.OrderId}",
                    Amount = new Sdk.AmountWithBreakdown { CurrencyCode = command.Currency, Value = FormatAmount(command.Amount) },
                    Description = command.Description,
                    CustomId = command.OrderId.ToString(CultureInfo.InvariantCulture),
                    InvoiceId = command.InvoiceId,
                },
            ],
            PaymentSource = new Sdk.PaymentSource { Card = card },
        };

        var order = await WriteAsync("create order", command.RequestId,
            ct => _client.Orders.CreateOrder(new OrdersRequests.CreateOrderRequest
            {
                Body = body,
                PayPalRequestId = command.RequestId,
                Prefer = PreferRepresentation,
            }, cancellationToken: ct),
            settle: null, cancellationToken);

        EnsureNoPayerAction(order.Status, order.Id);

        var authorization = FirstAuthorization(order.PurchaseUnits);
        var cardResponse = order.PaymentSource?.Card;
        var orderId = order.Id ?? throw Unexpected("create order", "PayPal returned an order without an id.");

        if (authorization is null)
        {
            // The single-step create did not authorize; authorize the (card-funded) order explicitly.
            if (order.Status != SdkEnums.OrderStatus.Created && order.Status != SdkEnums.OrderStatus.Approved)
                throw new PaymentException(PaymentErrorCode.ProviderRejected,
                    $"PayPal returned order {orderId} in status {order.Status?.Value ?? "unknown"} without an authorization.");

            var authorizeRequestId = $"{command.RequestId}-authorize";
            var authorized = await WriteAsync("authorize order", authorizeRequestId,
                ct => _client.Orders.AuthorizeOrder(new OrdersRequests.AuthorizeOrderRequest
                {
                    Id = orderId,
                    PayPalRequestId = authorizeRequestId,
                    Prefer = PreferRepresentation,
                }, cancellationToken: ct),
                settle: null, cancellationToken);

            EnsureNoPayerAction(authorized.Status, orderId);
            authorization = FirstAuthorization(authorized.PurchaseUnits);
            cardResponse = authorized.PaymentSource?.Card ?? cardResponse;
        }

        if (authorization?.Id is null || authorization.Amount is null)
            throw new PaymentException(PaymentErrorCode.ProviderRejected, $"PayPal did not return an authorization for order {orderId}.");

        var status = authorization.Status?.Value ?? "UNKNOWN";
        if (authorization.Status == SdkEnums.AuthorizationStatus.Denied)
        {
            var processorCode = authorization.ProcessorResponse?.ResponseCode?.Value;
            _logger.LogWarning("PayPal denied authorization {AuthorizationId} of order {PayPalOrderId} (processor response {ProcessorResponse}).",
                authorization.Id, orderId, processorCode ?? "n/a");
            throw new PaymentException(PaymentErrorCode.Declined,
                $"The card was declined{(processorCode is null ? "" : $" (processor response {processorCode})")}.",
                providerIssue: processorCode);
        }

        return new AuthorizationResult(
            orderId,
            authorization.Id,
            status,
            ParseAmount(authorization.Amount.Value),
            authorization.Amount.CurrencyCode,
            ParseTime(authorization.CreateTime),
            ParseTime(authorization.ExpirationTime),
            cardResponse?.Brand?.Value,
            cardResponse?.LastDigits);
    }

    private static Sdk.AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<Sdk.PurchaseUnit>? units) =>
        units?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();

    private void EnsureNoPayerAction(SdkEnums.OrderStatus? status, string? orderId)
    {
        if (status == SdkEnums.OrderStatus.PayerActionRequired)
        {
            _logger.LogWarning("PayPal answered order {PayPalOrderId} with PAYER_ACTION_REQUIRED (shopper challenge in a browser); not supported.", orderId);
            throw new PaymentException(PaymentErrorCode.PayerActionRequired,
                "PayPal requires the shopper to complete a card challenge (3-D Secure) in a browser. This store only supports payments that need no shopper approval step; use another card.");
        }
    }

    // ------------------------------------------------------------------ authorization lifecycle

    public async Task<AuthorizationState> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        var authorization = await ReadAsync("get authorization",
            ct => _client.Payments.GetAuthorizedPayment(new PaymentsRequests.GetAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
            }, cancellationToken: ct),
            cancellationToken);
        return ToState(authorization, authorizationId);
    }

    public async Task<AuthorizationState> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId,
        CancellationToken cancellationToken)
    {
        var authorization = await WriteAsync("reauthorize", requestId,
            ct => _client.Payments.ReauthorizePayment(new PaymentsRequests.ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = PreferRepresentation,
                Body = new Sdk.ReauthorizeRequest { Amount = Money(amount, currency) },
            }, cancellationToken: ct),
            settle: null, cancellationToken);
        return ToState(authorization, authorizationId);
    }

    public async Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId,
        string requestId, CancellationToken cancellationToken)
    {
        var capture = await WriteAsync("capture", requestId,
            ct => _client.Payments.CaptureAuthorizedPayment(new PaymentsRequests.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = PreferRepresentation,
                Body = new Sdk.CaptureRequest
                {
                    Amount = Money(amount, currency),
                    FinalCapture = true,
                },
            }, cancellationToken: ct),
            settle: null, cancellationToken);

        if (capture.Id is null || capture.Amount is null)
            throw Unexpected("capture", $"PayPal returned a capture of authorization {authorizationId} without an id or amount.");

        var breakdown = capture.SellerReceivableBreakdown;
        return new CaptureResult(
            capture.Id,
            capture.Status?.Value ?? "UNKNOWN",
            ParseAmount(capture.Amount.Value),
            capture.Amount.CurrencyCode,
            breakdown?.PaypalFee is null ? null : ParseAmount(breakdown.PaypalFee.Value),
            breakdown?.NetAmount is null ? null : ParseAmount(breakdown.NetAmount.Value),
            capture.StatusDetails?.Reason?.Value,
            ParseTime(capture.CreateTime));
    }

    public async Task<AuthorizationState> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        try
        {
            var authorization = await WriteAsync("void", requestId,
                ct => _client.Payments.VoidPayment(new PaymentsRequests.VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId,
                    Prefer = PreferRepresentation,
                }, cancellationToken: ct),
                // An inconclusive void is settled by reading the authorization back.
                settle: async ct =>
                {
                    var current = await _client.Payments.GetAuthorizedPayment(
                        new PaymentsRequests.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
                    return current.Status == SdkEnums.AuthorizationStatus.Voided ? current : null;
                },
                cancellationToken);
            return ToState(authorization, authorizationId);
        }
        catch (PaymentException ex) when (ex.Code is PaymentErrorCode.ProviderRejected or PaymentErrorCode.InvalidState)
        {
            // Already voided (e.g. by an earlier request whose answer was lost) counts as success.
            var current = await GetAuthorizationAsync(authorizationId, cancellationToken);
            if (string.Equals(current.Status, "VOIDED", StringComparison.OrdinalIgnoreCase))
                return current;
            throw;
        }
    }

    private static AuthorizationState ToState(Sdk.PaymentAuthorization authorization, string fallbackId) =>
        new(authorization.Id ?? fallbackId,
            authorization.Status?.Value ?? "UNKNOWN",
            authorization.Amount is null ? null : ParseAmount(authorization.Amount.Value),
            authorization.Amount?.CurrencyCode,
            ParseTime(authorization.CreateTime),
            ParseTime(authorization.ExpirationTime));

    // ------------------------------------------------------------------ refunds

    public async Task<RefundResult> RefundAsync(string captureId, decimal amount, string currency, string invoiceId, string requestId,
        string? noteToPayer, CancellationToken cancellationToken)
    {
        var refund = await WriteAsync("refund", requestId,
            ct => _client.Payments.RefundCapturedPayment(new PaymentsRequests.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = PreferRepresentation,
                Body = new Sdk.RefundRequest
                {
                    Amount = Money(amount, currency),
                    NoteToPayer = noteToPayer,
                },
            }, cancellationToken: ct),
            settle: null, cancellationToken);

        if (refund.Id is null)
            throw Unexpected("refund", $"PayPal returned a refund of capture {captureId} without an id.");

        return new RefundResult(
            refund.Id,
            refund.Status?.Value ?? "UNKNOWN",
            refund.Amount is null ? amount : ParseAmount(refund.Amount.Value),
            refund.Amount?.CurrencyCode ?? currency,
            refund.StatusDetails?.Reason?.Value,
            ParseTime(refund.CreateTime));
    }

    // ------------------------------------------------------------------ vault

    public async Task<SavedCardResult> SaveCardAsync(CardDetails card, string? providerCustomerId, string requestId,
        CancellationToken cancellationToken)
    {
        var setupRequestId = $"{requestId}-setup";
        var setup = await WriteAsync("create setup token", setupRequestId,
            ct => _client.Vault.CreateSetupToken(new VaultRequests.CreateSetupTokenRequest
            {
                PayPalRequestId = setupRequestId,
                Body = new Sdk.SetupTokenRequest
                {
                    Customer = providerCustomerId is null ? null : new Sdk.Customer { Id = providerCustomerId },
                    PaymentSource = new Sdk.SetupTokenRequestPaymentSource
                    {
                        Card = new Sdk.SetupTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = MapAddress(card.BillingAddress),
                        },
                    },
                },
            }, cancellationToken: ct),
            settle: null, cancellationToken);

        if (setup.Status == SdkEnums.PaymentTokenStatus.PayerActionRequired)
        {
            _logger.LogWarning("PayPal answered setup token {SetupTokenId} with PAYER_ACTION_REQUIRED (shopper challenge in a browser); not supported.", setup.Id);
            throw new PaymentException(PaymentErrorCode.PayerActionRequired,
                "PayPal requires the shopper to complete a card challenge (3-D Secure) in a browser before this card can be saved. This store does not support that step; use another card.");
        }
        if (setup.Id is null)
            throw Unexpected("create setup token", "PayPal returned a setup token without an id.");

        var customerId = setup.Customer?.Id ?? providerCustomerId;
        var tokenRequestId = $"{requestId}-token";
        var token = await WriteAsync("create payment token", tokenRequestId,
            ct => _client.Vault.CreatePaymentToken(new VaultRequests.CreatePaymentTokenRequest
            {
                PayPalRequestId = tokenRequestId,
                Body = new Sdk.PaymentTokenRequest
                {
                    Customer = customerId is null ? null : new Sdk.Customer { Id = customerId },
                    PaymentSource = new Sdk.PaymentTokenRequestPaymentSource
                    {
                        Token = new Sdk.VaultTokenRequest { Id = setup.Id, Type = SdkEnums.VaultTokenRequestType.SetupToken },
                    },
                },
            }, cancellationToken: ct),
            settle: null, cancellationToken);

        if (token.Id is null)
            throw Unexpected("create payment token", "PayPal returned a payment token without an id.");

        var vaulted = token.PaymentSource?.Card;
        var setupCard = setup.PaymentSource?.Card;
        var returnedCustomer = token.Customer?.Id ?? customerId;
        if (returnedCustomer is null)
            _logger.LogWarning("PayPal returned payment token {TokenId} without a customer id.", token.Id);

        return new SavedCardResult(
            token.Id,
            returnedCustomer,
            vaulted?.Brand?.Value ?? setupCard?.Brand?.Value,
            vaulted?.LastDigits ?? setupCard?.LastDigits,
            vaulted?.Expiry ?? setupCard?.Expiry);
    }

    public async Task DeleteSavedCardAsync(string tokenId, CancellationToken cancellationToken)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        try
        {
            await _client.Vault.DeletePaymentToken(new VaultRequests.DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: cts.Token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // PayPal no longer knows the token: it is deleted.
        }
        catch (Exception ex) when (IsInconclusive(ex))
        {
            // Settle by reading the token back: 404 means the delete landed.
            try
            {
                using var readCts = new CancellationTokenSource(ReadBudget);
                await _client.Vault.GetPaymentToken(new VaultRequests.GetPaymentTokenRequest { Id = tokenId }, cancellationToken: readCts.Token);
            }
            catch (ApiException readEx) when (readEx.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }
            catch (Exception readEx) when (readEx is SdkException or OperationCanceledException)
            {
                _logger.LogWarning(readEx, "Could not confirm deletion of PayPal payment token {TokenId}.", tokenId);
            }
            throw new PaymentException(PaymentErrorCode.OutcomeUnknown,
                "PayPal did not confirm the card deletion; repeat the request to retry.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "delete payment token");
        }
    }

    // ------------------------------------------------------------------ transaction search

    public async Task<ProviderTransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        if (to - from > SearchRange)
            throw new ArgumentOutOfRangeException(nameof(to), "PayPal searches at most 31 days per call.");

        var response = await ReadAsync("search transactions",
            ct => _client.TransactionSearch.SearchTransactions(new SearchRequests.SearchTransactionsRequest
            {
                StartDate = FormatSearchTime(from, roundUp: false),
                EndDate = FormatSearchTime(to, roundUp: true),
                Page = page,
                PageSize = pageSize,
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "Y",
            }, cancellationToken: ct),
            cancellationToken);

        var transactions = new List<ProviderTransaction>();
        foreach (var detail in response.TransactionDetails ?? [])
        {
            var info = detail.TransactionInfo;
            if (info?.TransactionId is null) continue;
            transactions.Add(new ProviderTransaction(
                info.TransactionId,
                info.TransactionEventCode,
                info.TransactionStatus,
                ParseTime(info.TransactionInitiationDate),
                info.TransactionAmount is null ? null : ParseAmount(info.TransactionAmount.Value),
                info.TransactionAmount?.CurrencyCode,
                info.FeeAmount is null ? null : ParseAmount(info.FeeAmount.Value),
                info.InvoiceId,
                info.CustomField,
                info.PaypalReferenceId));
        }

        return new ProviderTransactionPage(transactions, response.Page ?? page, response.TotalPages ?? page,
            ParseTime(response.LastRefreshedDatetime));
    }

    // ------------------------------------------------------------------ call plumbing

    /// <summary>
    /// A read, bounded by the read budget and the caller's cancellation. The SDK retries GETs on transient failures.
    /// </summary>
    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ReadBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PaymentException(PaymentErrorCode.ProviderUnavailable,
                $"PayPal did not answer the {operation} request within {ReadBudget.TotalSeconds:0} seconds.");
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation);
        }
    }

    /// <summary>
    /// A money-moving write. It is deliberately not tied to the caller's cancellation: once sent, the result must be
    /// recorded even if the caller goes away. An inconclusive answer is replayed once under the same PayPal request
    /// id (PayPal returns the original result instead of acting twice); <paramref name="settle"/> can settle it by a
    /// read instead.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, string requestId, Func<CancellationToken, Task<T>> call,
        Func<CancellationToken, Task<T?>>? settle, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested(); // never start a write for a caller that already left
        using var cts = new CancellationTokenSource(WriteBudget);
        Exception? inconclusive = null;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                return await call(cts.Token);
            }
            catch (Exception ex) when (IsInconclusive(ex))
            {
                inconclusive = ex;
                _logger.LogWarning("PayPal {Operation} (request id {RequestId}) was inconclusive on attempt {Attempt}: {Reason}.",
                    operation, requestId, attempt, Describe(ex));

                if (settle is not null)
                {
                    try
                    {
                        var settled = await settle(cts.Token);
                        if (settled is not null) return settled;
                    }
                    catch (Exception settleEx) when (settleEx is SdkException or OperationCanceledException)
                    {
                        _logger.LogWarning("Settling PayPal {Operation} (request id {RequestId}) by a read failed: {Reason}.",
                            operation, requestId, Describe(settleEx));
                    }
                }

                if (cts.IsCancellationRequested) break;
            }
            catch (SdkException ex)
            {
                throw Translate(ex, operation);
            }
        }

        _logger.LogWarning("PayPal {Operation} (request id {RequestId}) outcome is unknown; it will be settled by replaying the same request id.",
            operation, requestId);
        throw new PaymentException(PaymentErrorCode.OutcomeUnknown,
            $"PayPal did not confirm the {operation}. Nothing will be done twice: repeat the same request to settle it.",
            inconclusive);
    }

    /// <summary>
    /// True when PayPal may have acted although no usable answer arrived: transport failures, timeouts (including
    /// our own write budget), a 5xx, or a 2xx body that could not be read.
    /// </summary>
    private static bool IsInconclusive(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300 or >= 500,
        ApiException api => (int)api.StatusCode >= 500,
        OperationCanceledException => true,
        _ => false,
    };

    private static string Describe(Exception ex) => ex switch
    {
        ApiException api => $"HTTP {(int)api.StatusCode}",
        SdkTimeoutException t => $"no answer within {t.Timeout.TotalSeconds:0} s",
        SdkConnectionException => "connection failed",
        OperationCanceledException => "time budget exhausted",
        _ => ex.GetType().Name,
    };

    /// <summary>
    /// Converts an SDK failure into a caller-safe <see cref="PaymentException"/>, keeping PayPal's error name, issue and
    /// debug id. Typed error bodies are read on their concrete per-operation types.
    /// </summary>
    private PaymentException Translate(SdkException ex, string operation)
    {
        ProviderErrorInfo? info = ex switch
        {
            ApiException<CreateOrderError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, otherwise: _ => null),
            ApiException<AuthorizeOrderError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, otherwise: _ => null),
            ApiException<GetOrderError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, otherwise: _ => null),
            ApiException<GetAuthorizedPaymentError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, onNoContent: _ => null, otherwise: _ => null),
            ApiException<ReauthorizePaymentError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, onNoContent: _ => null, otherwise: _ => null),
            ApiException<CaptureAuthorizedPaymentError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, onNoContent: _ => null, otherwise: _ => null),
            ApiException<VoidPaymentError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, onNoContent: _ => null, otherwise: _ => null),
            ApiException<RefundCapturedPaymentError> e => e.Error.Match<ProviderErrorInfo?>(onError: FromError, onNoContent: _ => null, otherwise: _ => null),
            ApiException<CreateSetupTokenError> e => e.Error.Match<ProviderErrorInfo?>(onErrorPaymentMethodTokens: FromVaultError, otherwise: _ => null),
            ApiException<CreatePaymentTokenError> e => e.Error.Match<ProviderErrorInfo?>(onErrorPaymentMethodTokens: FromVaultError, otherwise: _ => null),
            ApiException<DeletePaymentTokenError> e => e.Error.Match<ProviderErrorInfo?>(onErrorPaymentMethodTokens: FromVaultError, otherwise: _ => null),
            ApiException<GetPaymentTokenError> e => e.Error.Match<ProviderErrorInfo?>(onErrorPaymentMethodTokens: FromVaultError, otherwise: _ => null),
            _ => null,
        };

        switch (ex)
        {
            case AuthSchemeException:
                _logger.LogError(ex.InnerException, "PayPal rejected the application's credentials during {Operation}.", operation);
                return new PaymentException(PaymentErrorCode.ProviderConfiguration,
                    "The payment provider rejected this store's credentials.", ex);

            case ResponseDeserializationException rde when (int)rde.StatusCode < 400:
                _logger.LogError(ex, "PayPal {Operation} returned HTTP {Status} with a body that could not be read.", operation, (int)rde.StatusCode);
                return new PaymentException(PaymentErrorCode.ProviderUnavailable,
                    $"PayPal returned a response to the {operation} request that could not be processed.", ex);

            case SdkTimeoutException:
            case SdkConnectionException:
                return new PaymentException(PaymentErrorCode.ProviderUnavailable,
                    $"PayPal could not be reached for the {operation} request. Please try again.", ex);

            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} issue={Issue} debug_id={DebugId}.",
                    operation, status, info?.Name ?? "-", info?.Issue ?? "-", info?.DebugId ?? "-");

                var detail = info is null
                    ? $"PayPal refused the {operation} request (HTTP {status})."
                    : $"PayPal refused the {operation} request: {info.Issue ?? info.Name}{(info.Description is null ? "" : $" – {info.Description}")}.";

                var code = status switch
                {
                    401 or 403 => PaymentErrorCode.ProviderConfiguration,
                    404 => PaymentErrorCode.ProviderRejected,
                    409 => PaymentErrorCode.InvalidState,
                    429 => PaymentErrorCode.ProviderUnavailable,
                    >= 500 => PaymentErrorCode.ProviderUnavailable,
                    _ => PaymentErrorCode.ProviderRejected,
                };
                if (code == PaymentErrorCode.ProviderConfiguration)
                    detail = "The payment provider refused this store's credentials or permissions for this operation.";
                return new PaymentException(code, detail, ex, info?.DebugId, info?.Issue ?? info?.Name, status);

            default:
                _logger.LogError(ex, "PayPal {Operation} failed unexpectedly.", operation);
                return new PaymentException(PaymentErrorCode.ProviderUnavailable, $"The {operation} request to PayPal failed.", ex);
        }
    }

    private sealed record ProviderErrorInfo(string Name, string? Issue, string? Description, string DebugId);

    private static ProviderErrorInfo FromError(Sdk.Error e)
    {
        var first = e.Details?.FirstOrDefault();
        return new ProviderErrorInfo(e.Name, first?.Issue, first?.Description ?? e.Message, e.DebugId);
    }

    private static ProviderErrorInfo FromVaultError(Sdk.ErrorPaymentMethodTokens e)
    {
        var first = e.Details?.FirstOrDefault();
        return new ProviderErrorInfo(e.Name, first?.Issue, first?.Description ?? e.Message, e.DebugId);
    }

    private PaymentException Unexpected(string operation, string message)
    {
        _logger.LogError("PayPal {Operation}: {Message}", operation, message);
        return new PaymentException(PaymentErrorCode.ProviderUnavailable, message);
    }

    // ------------------------------------------------------------------ formatting

    private static Sdk.Money Money(decimal amount, string currency) =>
        new() { CurrencyCode = currency, Value = FormatAmount(amount) };

    public static string FormatAmount(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    public static decimal ParseAmount(string value) =>
        decimal.Parse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    public static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    /// <summary>RFC 3339 with whole seconds, in UTC, as Transaction Search requires.</summary>
    public static string FormatSearchTime(DateTimeOffset value, bool roundUp)
    {
        var utc = value.ToUniversalTime();
        var truncated = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, TimeSpan.Zero);
        if (roundUp && truncated < utc) truncated = truncated.AddSeconds(1);
        return truncated.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private static Sdk.Address? MapAddress(CardBillingAddress? address) => address is null
        ? null
        : new Sdk.Address
        {
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea2 = address.City,
            AdminArea1 = address.State,
            PostalCode = address.PostalCode,
            CountryCode = address.CountryCode.ToUpperInvariant(),
        };
}
