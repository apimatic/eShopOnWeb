using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
using PayPalError = PayPalServerSdk.Models.Error;
using PayPalOrder = PayPalServerSdk.Models.Order;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

/// <summary>
/// <see cref="IPaymentGateway"/> over the PayPal Server SDK. Every write carries the caller's
/// PayPal-Request-Id; a write whose outcome is unknown (connection lost, timeout, 5xx, unreadable 2xx)
/// is settled here — by re-reading PayPal or re-sending the same PayPal-Request-Id — before giving up
/// with <see cref="PaymentErrorKind.OutcomeUnknown"/>. Card data is never logged.
/// </summary>
public sealed class PayPalPaymentGateway : IPaymentGateway
{
    /// <summary>Ask PayPal for the full resource, not just id/status (needed for authorization details and the fee breakdown).</summary>
    internal const string ReturnRepresentation = "return=representation";

    /// <summary>PayPal's transaction search accepts at most 31 days per request.</summary>
    internal static readonly TimeSpan MaxSearchWindow = TimeSpan.FromDays(31) - TimeSpan.FromSeconds(1);
    internal const int SearchPageSize = 500;
    internal const int MaxSearchPagesPerWindow = 20;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<PayPalPaymentGateway> _logger;

    public PayPalPaymentGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, TimeProvider time, ILogger<PayPalPaymentGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public string Currency => _settings.ResolvedCurrency;

    // ================================================================== orders: create + authorize

    public async Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken)
    {
        var createRequest = new CreateOrderRequest
        {
            PayPalRequestId = command.CreateRequestId,
            Prefer = ReturnRepresentation,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        ReferenceId = $"eshop-order-{command.OrderId}",
                        CustomId = command.OrderId.ToString(CultureInfo.InvariantCulture),
                        InvoiceId = command.InvoiceId,
                        Description = command.Description,
                        Amount = new AmountWithBreakdown
                        {
                            CurrencyCode = command.Amount.Currency,
                            Value = FormatAmount(command.Amount.Value),
                        },
                    },
                ],
                PaymentSource = new PaymentSource { Card = ToCardRequest(command) },
            },
        };

        // Re-sending the same PayPal-Request-Id returns the order PayPal already created.
        var created = await WriteWithResendAsync("create order",
            ct => InvokeAsync<PayPalOrder, CreateOrderError>("create order", isWrite: true,
                c => _client.Orders.CreateOrder(createRequest, cancellationToken: c), TranslateCreateOrder, ct),
            cancellationToken);

        var payPalOrderId = created.Id ?? throw Unreadable("create order", "PayPal returned an order without an id.");
        EnsureNoPayerAction(created.Status, payPalOrderId);

        var card = created.PaymentSource?.Card;
        var existing = FirstAuthorization(created.PurchaseUnits);
        if (existing is not null)
        {
            return new AuthorizationResult(payPalOrderId, ToSnapshot(existing), card?.Brand?.Value, card?.LastDigits);
        }

        var authorizeRequest = new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = command.AuthorizeRequestId,
            Prefer = ReturnRepresentation,
            Body = new OrderAuthorizeRequest(),
        };

        IReadOnlyList<PurchaseUnit>? purchaseUnits;
        OrderStatus? orderStatus;
        CardResponse? authorizedCard;
        try
        {
            var authorized = await InvokeAsync<OrderAuthorizeResponse, AuthorizeOrderError>("authorize order", isWrite: true,
                c => _client.Orders.AuthorizeOrder(authorizeRequest, cancellationToken: c), TranslateAuthorizeOrder, cancellationToken);
            purchaseUnits = authorized.PurchaseUnits;
            orderStatus = authorized.Status;
            authorizedCard = authorized.PaymentSource?.Card;
        }
        catch (PaymentException ex) when (ex.Kind == PaymentErrorKind.OutcomeUnknown)
        {
            // Settle: did PayPal authorize the order? Read it back; if not, re-send the same PayPal-Request-Id.
            _logger.LogWarning(ex, "Authorize of PayPal order {PayPalOrderId} has an unknown outcome; re-reading the order.", payPalOrderId);
            var reread = await TryReadOrderAsync(payPalOrderId, cancellationToken);
            if (reread is not null && FirstAuthorization(reread.PurchaseUnits) is not null)
            {
                purchaseUnits = reread.PurchaseUnits;
                orderStatus = reread.Status;
                authorizedCard = reread.PaymentSource?.Card;
            }
            else
            {
                var resent = await InvokeAsync<OrderAuthorizeResponse, AuthorizeOrderError>("authorize order", isWrite: true,
                    c => _client.Orders.AuthorizeOrder(authorizeRequest, cancellationToken: c), TranslateAuthorizeOrder, cancellationToken);
                purchaseUnits = resent.PurchaseUnits;
                orderStatus = resent.Status;
                authorizedCard = resent.PaymentSource?.Card;
            }
        }

        EnsureNoPayerAction(orderStatus, payPalOrderId);
        var authorization = FirstAuthorization(purchaseUnits)
            ?? throw Unreadable("authorize order", $"PayPal did not return an authorization for order {payPalOrderId}.");
        card = authorizedCard ?? card;
        return new AuthorizationResult(payPalOrderId, ToSnapshot(authorization), card?.Brand?.Value, card?.LastDigits);
    }

    private static CardRequest ToCardRequest(AuthorizePaymentCommand command)
    {
        if (command.VaultId is not null)
        {
            return new CardRequest { VaultId = command.VaultId };
        }

        var card = command.Card ?? throw PaymentException.Invalid("Card details are required.");
        return new CardRequest
        {
            Name = card.NameOnCard,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = ToAddress(card.BillingAddress),
        };
    }

    private static PayPalServerSdk.Models.Address? ToAddress(CardBillingAddress? address) =>
        address is null
            ? null
            : new PayPalServerSdk.Models.Address
            {
                AddressLine1 = address.AddressLine1,
                AddressLine2 = address.AddressLine2,
                AdminArea2 = address.City,
                AdminArea1 = address.State,
                PostalCode = address.PostalCode,
                CountryCode = address.CountryCode,
            };

    private void EnsureNoPayerAction(OrderStatus? status, string payPalOrderId)
    {
        if (status == OrderStatus.PayerActionRequired)
        {
            // The task forbids a browser approval round-trip: surface it as an explicit, reportable failure.
            _logger.LogError("PayPal order {PayPalOrderId} requires payer action (e.g. 3-D Secure challenge); browser approval is not supported.", payPalOrderId);
            throw new PaymentException(PaymentErrorKind.PayerActionRequired,
                $"PayPal requires the shopper to complete an authentication challenge in a browser (order status {status.Value}) for PayPal order {payPalOrderId}. Browser approval is not supported by this API; no money was taken.");
        }
    }

    private static AuthorizationWithAdditionalData? FirstAuthorization(IReadOnlyList<PurchaseUnit>? purchaseUnits) =>
        purchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault(a => a is not null);

    private async Task<PayPalOrder?> TryReadOrderAsync(string payPalOrderId, CancellationToken cancellationToken)
    {
        try
        {
            return await InvokeAsync<PayPalOrder, GetOrderError>("get order", isWrite: false,
                c => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: c), TranslateGetOrder, cancellationToken);
        }
        catch (PaymentException ex)
        {
            _logger.LogWarning(ex, "Re-reading PayPal order {PayPalOrderId} failed.", payPalOrderId);
            return null;
        }
    }

    // ================================================================== authorizations

    public async Task<AuthorizationSnapshot> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        var authorization = await InvokeAsync<PaymentAuthorization, GetAuthorizedPaymentError>("get authorization", isWrite: false,
            c => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: c),
            TranslateGetAuthorizedPayment, cancellationToken);
        return ToSnapshot(authorization);
    }

    public async Task<AuthorizationSnapshot> ReauthorizeAsync(string authorizationId, PaymentAmount amount, string requestId, CancellationToken cancellationToken)
    {
        var request = new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = ReturnRepresentation,
            Body = new ReauthorizeRequest { Amount = ToMoney(amount) },
        };

        var reauthorized = await WriteWithResendAsync("reauthorize",
            ct => InvokeAsync<PaymentAuthorization, ReauthorizePaymentError>("reauthorize", isWrite: true,
                c => _client.Payments.ReauthorizePayment(request, cancellationToken: c), TranslateReauthorizePayment, ct),
            cancellationToken);
        return ToSnapshot(reauthorized);
    }

    public async Task<AuthorizationSnapshot> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        var request = new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = ReturnRepresentation,
        };

        try
        {
            var voided = await InvokeAsync<PaymentAuthorization, VoidPaymentError>("void authorization", isWrite: true,
                c => _client.Payments.VoidPayment(request, cancellationToken: c), TranslateVoidPayment, cancellationToken);
            return ToSnapshot(voided);
        }
        catch (PaymentException ex) when (ex.Kind == PaymentErrorKind.OutcomeUnknown)
        {
            // Settle: if the authorization is voided, the void landed; otherwise re-send the same PayPal-Request-Id.
            _logger.LogWarning(ex, "Void of authorization {AuthorizationId} has an unknown outcome; re-reading it.", authorizationId);
            try
            {
                var current = await GetAuthorizationAsync(authorizationId, cancellationToken);
                if (string.Equals(current.Status, AuthorizationStatus.Voided.Value, StringComparison.OrdinalIgnoreCase))
                {
                    return current;
                }
            }
            catch (PaymentException readFailure)
            {
                _logger.LogWarning(readFailure, "Re-reading authorization {AuthorizationId} failed.", authorizationId);
            }

            var resent = await InvokeAsync<PaymentAuthorization, VoidPaymentError>("void authorization", isWrite: true,
                c => _client.Payments.VoidPayment(request, cancellationToken: c), TranslateVoidPayment, cancellationToken);
            return ToSnapshot(resent);
        }
    }

    // ================================================================== captures

    public async Task<CaptureResult> CaptureAsync(string authorizationId, PaymentAmount amount, string requestId, CancellationToken cancellationToken)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = ReturnRepresentation,
            Body = new CaptureRequest
            {
                Amount = ToMoney(amount),
                FinalCapture = true,
            },
        };

        // Re-sending the same PayPal-Request-Id returns the capture PayPal already made (never a second capture).
        var captured = await WriteWithResendAsync("capture",
            ct => InvokeAsync<CapturedPayment, CaptureAuthorizedPaymentError>("capture", isWrite: true,
                c => _client.Payments.CaptureAuthorizedPayment(request, cancellationToken: c), TranslateCaptureAuthorizedPayment, ct),
            cancellationToken);

        if (captured.SellerReceivableBreakdown is null && captured.Id is not null)
        {
            // The fee breakdown is what the operator needs to see; fetch the full capture if it was not returned.
            try
            {
                return await GetCaptureAsync(captured.Id, cancellationToken);
            }
            catch (PaymentException ex)
            {
                _logger.LogWarning(ex, "Capture {CaptureId} succeeded but its fee breakdown could not be read.", captured.Id);
            }
        }

        return ToCaptureResult(captured, amount.Currency);
    }

    public async Task<CaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        var capture = await InvokeAsync<CapturedPayment, GetCapturedPaymentError>("get capture", isWrite: false,
            c => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: c),
            TranslateGetCapturedPayment, cancellationToken);
        return ToCaptureResult(capture, Currency);
    }

    // ================================================================== refunds

    public async Task<RefundResult> RefundAsync(string captureId, PaymentAmount amount, string orderReference, string requestId, CancellationToken cancellationToken)
    {
        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = ReturnRepresentation,
            Body = new RefundRequest
            {
                Amount = ToMoney(amount),
                CustomId = orderReference,
            },
        };

        // Same PayPal-Request-Id → PayPal returns the refund it already made instead of refunding twice.
        var refund = await WriteWithResendAsync("refund",
            ct => InvokeAsync<PayPalServerSdk.Models.Refund, RefundCapturedPaymentError>("refund", isWrite: true,
                c => _client.Payments.RefundCapturedPayment(request, cancellationToken: c), TranslateRefundCapturedPayment, ct),
            cancellationToken);

        var id = refund.Id ?? throw Unreadable("refund", "PayPal returned a refund without an id.");
        return new RefundResult(
            id,
            refund.Status?.Value ?? "UNKNOWN",
            ParseAmount(refund.Amount?.Value) ?? amount.Value,
            refund.Amount?.CurrencyCode ?? amount.Currency,
            ParseTime(refund.CreateTime));
    }

    // ================================================================== vault

    public async Task<VaultedCard> SaveCardAsync(CardDetails card, string? customerId, string requestId, CancellationToken cancellationToken)
    {
        var request = new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                Customer = customerId is null ? null : new Customer { Id = customerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.NameOnCard,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = ToAddress(card.BillingAddress),
                    },
                },
            },
        };

        var token = await WriteWithResendAsync("save card",
            ct => InvokeAsync<PaymentTokenResponse, CreatePaymentTokenError>("save card", isWrite: true,
                c => _client.Vault.CreatePaymentToken(request, cancellationToken: c), TranslateCreatePaymentToken, ct),
            cancellationToken);

        var vaultId = token.Id ?? throw Unreadable("save card", "PayPal returned a saved card without an id.");
        var vaultCustomerId = token.Customer?.Id ?? customerId
            ?? throw Unreadable("save card", "PayPal returned a saved card without a customer id.");
        var savedCard = token.PaymentSource?.Card;
        return new VaultedCard(vaultId, vaultCustomerId, savedCard?.Brand?.Value, savedCard?.LastDigits, savedCard?.Expiry ?? card.Expiry);
    }

    public async Task DeleteCardAsync(string vaultId, CancellationToken cancellationToken)
    {
        try
        {
            await DeleteTokenAsync(vaultId, cancellationToken);
        }
        catch (PaymentException ex) when (ex.Kind == PaymentErrorKind.OutcomeUnknown)
        {
            // Settle: a token PayPal no longer has is deleted; otherwise send the (idempotent) DELETE again.
            _logger.LogWarning(ex, "Delete of a saved card has an unknown outcome; re-reading the vault token.");
            if (await TokenIsGoneAsync(vaultId, cancellationToken))
            {
                return;
            }

            await DeleteTokenAsync(vaultId, cancellationToken);
        }
    }

    private async Task DeleteTokenAsync(string vaultId, CancellationToken cancellationToken)
    {
        try
        {
            await InvokeAsync<bool, DeletePaymentTokenError>("delete saved card", isWrite: true,
                async c =>
                {
                    await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: c);
                    return true;
                },
                TranslateDeletePaymentToken, cancellationToken);
        }
        catch (PaymentException ex) when (ex.ProviderStatusCode == (int)HttpStatusCode.NotFound)
        {
            // Already gone at PayPal: the outcome the caller wants.
        }
    }

    private async Task<bool> TokenIsGoneAsync(string vaultId, CancellationToken cancellationToken)
    {
        try
        {
            await InvokeAsync<PaymentTokenResponse, GetPaymentTokenError>("get saved card", isWrite: false,
                c => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, cancellationToken: c),
                TranslateGetPaymentToken, cancellationToken);
            return false;
        }
        catch (PaymentException ex) when (ex.ProviderStatusCode == (int)HttpStatusCode.NotFound)
        {
            return true;
        }
    }

    // ================================================================== reporting

    public async Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var transactions = new List<ProviderTransaction>();
        var truncated = new List<TransactionWindow>();
        DateTimeOffset? lastRefreshed = null;

        // Transactions cannot be in the future; PayPal's search covers whole-second RFC 3339 bounds.
        var end = Min(to, _time.GetUtcNow());
        var windowStart = from;
        while (windowStart < end)
        {
            var windowEnd = Min(windowStart + MaxSearchWindow, end);
            var complete = await SearchWindowAsync(windowStart, windowEnd, transactions, refreshed => lastRefreshed ??= refreshed, cancellationToken);
            if (!complete)
            {
                truncated.Add(new TransactionWindow(windowStart, windowEnd));
            }

            windowStart = windowEnd;
        }

        var distinct = transactions
            .GroupBy(t => (t.TransactionId, t.EventCode))
            .Select(g => g.First())
            .ToList();
        return new TransactionSearchResult(distinct, truncated.Count == 0, truncated, lastRefreshed);
    }

    /// <returns>false when the window was cut short by the page cap or a page that did not advance.</returns>
    private async Task<bool> SearchWindowAsync(DateTimeOffset from, DateTimeOffset to, List<ProviderTransaction> sink, Action<DateTimeOffset?> onRefreshed, CancellationToken cancellationToken)
    {
        var page = 1;
        while (true)
        {
            var request = new SearchTransactionsRequest
            {
                StartDate = FormatSearchTime(from),
                EndDate = FormatSearchTime(to),
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N",
                PageSize = SearchPageSize,
                Page = page,
            };

            var response = await InvokeAsync<SearchResponse, RawError>("search transactions", isWrite: false,
                c => _client.TransactionSearch.SearchTransactions(request, cancellationToken: c), TranslateSearchTransactions, cancellationToken);

            onRefreshed(ParseTime(response.LastRefreshedDatetime));
            var details = response.TransactionDetails ?? [];
            foreach (var info in details.Select(d => d?.TransactionInfo))
            {
                if (info?.TransactionId is null)
                {
                    continue;
                }

                sink.Add(new ProviderTransaction(
                    info.TransactionId,
                    info.TransactionEventCode,
                    info.TransactionStatus,
                    ParseAmount(info.TransactionAmount?.Value),
                    info.TransactionAmount?.CurrencyCode,
                    ParseAmount(info.FeeAmount?.Value),
                    info.InvoiceId,
                    info.CustomField,
                    info.PaypalReferenceId,
                    ParseTime(info.TransactionInitiationDate)));
            }

            var totalPages = response.TotalPages ?? 1;
            if (page >= totalPages)
            {
                return true;
            }

            if (details.Count == 0)
            {
                // A page that is empty while more pages are announced does not advance: stop rather than spin.
                _logger.LogWarning("PayPal transaction search returned an empty page {Page} of {TotalPages}; stopping this window.", page, totalPages);
                return false;
            }

            if (page >= MaxSearchPagesPerWindow)
            {
                _logger.LogWarning("PayPal transaction search for {From:o}..{To:o} has {TotalPages} pages; stopped at the cap of {Cap}.", from, to, totalPages, MaxSearchPagesPerWindow);
                return false;
            }

            page++;
        }
    }

    // ================================================================== invocation + error translation

    /// <summary>
    /// Re-sends a write once with the same PayPal-Request-Id when its first outcome is unknown. PayPal
    /// answers a repeated request id with the original result, so this settles the outcome without a
    /// second effect; if the re-send is also inconclusive the outcome stays unknown for the caller to resume.
    /// </summary>
    private async Task<T> WriteWithResendAsync<T>(string operation, Func<CancellationToken, Task<T>> write, CancellationToken cancellationToken)
    {
        try
        {
            return await write(cancellationToken);
        }
        catch (PaymentException ex) when (ex.Kind == PaymentErrorKind.OutcomeUnknown)
        {
            _logger.LogWarning(ex, "PayPal {Operation} has an unknown outcome; re-sending with the same PayPal-Request-Id to settle it.", operation);
            return await write(cancellationToken);
        }
    }

    /// <summary>
    /// Runs one SDK call under the total call budget and turns every SDK failure into a caller-safe
    /// <see cref="PaymentException"/>. The caller's own cancellation propagates untouched.
    /// </summary>
    private async Task<T> InvokeAsync<T, TError>(
        string operation,
        bool isWrite,
        Func<CancellationToken, Task<T>> call,
        Func<string, bool, ApiException<TError>, PaymentException> translate,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_settings.CallBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (ApiException<TError> ex)
        {
            throw translate(operation, isWrite, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "PayPal {Operation} returned HTTP {Status} with a body that could not be read as {TargetType}.", operation, status, ex.TargetType.Name);
            if (status is >= 200 and < 300)
            {
                // The call succeeded but we cannot read what happened.
                throw new PaymentException(isWrite ? PaymentErrorKind.OutcomeUnknown : PaymentErrorKind.ProviderUnavailable,
                    $"PayPal answered the {operation} but the reply could not be read.", ex) { ProviderStatusCode = status };
            }

            throw new PaymentException(KindForStatus(status, isWrite), $"PayPal rejected the {operation} (HTTP {status}).", ex) { ProviderStatusCode = status };
        }
        catch (SdkConnectionException ex)
        {
            // Includes SdkTimeoutException. On a write the request may have reached PayPal.
            _logger.LogError(ex, "PayPal {Operation} failed without a usable response ({Method} {Path}).", operation, ex.Method, ex.RequestUri?.AbsolutePath);
            throw new PaymentException(isWrite ? PaymentErrorKind.OutcomeUnknown : PaymentErrorKind.ProviderUnavailable,
                $"PayPal did not answer the {operation}.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("PayPal {Operation} exceeded the {Budget}s call budget.", operation, _settings.CallBudget.TotalSeconds);
            throw new PaymentException(isWrite ? PaymentErrorKind.OutcomeUnknown : PaymentErrorKind.ProviderUnavailable,
                $"PayPal did not answer the {operation} in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            // Our credentials (or the token endpoint) failed: not the caller's fault. Nothing was sent.
            _logger.LogError(ex.InnerException ?? ex, "PayPal authentication failed for {Operation}; check PayPal:ClientId / PayPal:ClientSecret / PayPal:BaseUrl.", operation);
            throw new PaymentException(PaymentErrorKind.ProviderUnavailable, "The payment provider is unavailable (authentication failed).", ex);
        }
    }

    private static PaymentErrorKind KindForStatus(int status, bool isWrite) => status switch
    {
        401 or 403 or 429 => PaymentErrorKind.ProviderUnavailable, // our credentials / permissions / quota
        >= 400 and < 500 => PaymentErrorKind.ProviderRejected,
        _ => isWrite ? PaymentErrorKind.OutcomeUnknown : PaymentErrorKind.ProviderUnavailable, // 5xx: a write may have landed
    };

    private PaymentException FromPayPalError(string operation, bool isWrite, HttpStatusCode statusCode, PayPalError error, Exception inner) =>
        FromErrorParts(operation, isWrite, statusCode, error.Name, error.Message, error.DebugId,
            error.Details?.Where(d => d is not null).Select(d => (d.Issue, d.Field, d.Description)).ToList(), inner);

    private PaymentException FromVaultError(string operation, bool isWrite, HttpStatusCode statusCode, ErrorPaymentMethodTokens error, Exception inner) =>
        FromErrorParts(operation, isWrite, statusCode, error.Name, error.Message, error.DebugId,
            error.Details?.Where(d => d is not null).Select(d => (d.Issue, d.Field, d.Description)).ToList(), inner);

    private PaymentException FromErrorParts(string operation, bool isWrite, HttpStatusCode statusCode, string name, string message, string debugId,
        IReadOnlyList<(string Issue, string? Field, string? Description)>? details, Exception inner)
    {
        var status = (int)statusCode;
        var firstIssue = details?.FirstOrDefault();
        // Never include detail "value" fields: PayPal may echo request input there.
        var issues = details is { Count: > 0 }
            ? string.Join("; ", details.Select(d => $"{d.Issue}{(d.Description is null ? string.Empty : $": {d.Description}")}{(d.Field is null ? string.Empty : $" ({d.Field})")}"))
            : message;
        _logger.LogWarning("PayPal rejected {Operation}: HTTP {Status} {Name}, issues [{Issues}], debug_id {DebugId}.", operation, status, name, issues, debugId);

        return new PaymentException(KindForStatus(status, isWrite), $"PayPal rejected the {operation}: {name} — {issues}.", inner)
        {
            ProviderStatusCode = status,
            ProviderErrorName = name,
            ProviderDebugId = debugId,
            ProviderIssue = firstIssue?.Issue,
        };
    }

    private PaymentException FromRawError(string operation, bool isWrite, HttpStatusCode statusCode, RawError raw, Exception inner)
    {
        var status = (int)statusCode;
        string? debugId = null;
        string? name = null;
        try
        {
            var parsed = raw.ReadAsJson<PayPalError>();
            debugId = parsed?.DebugId;
            name = parsed?.Name;
        }
        catch (Exception)
        {
            // Not PayPal's JSON error shape (a gateway/proxy page, an empty body): keep the status only.
        }

        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name}, debug_id {DebugId}.", operation, status, name ?? "(no body)", debugId ?? "n/a");
        return new PaymentException(KindForStatus(status, isWrite), $"PayPal could not complete the {operation} (HTTP {status}{(name is null ? string.Empty : $" {name}")}).", inner)
        {
            ProviderStatusCode = status,
            ProviderErrorName = name,
            ProviderDebugId = debugId,
        };
    }

    // SearchTransactions is a Case B operation: its error is the raw body.
    private PaymentException TranslateSearchTransactions(string op, bool isWrite, ApiException<RawError> ex) =>
        FromRawError(op, isWrite, ex.StatusCode, ex.Error, ex);

    private PaymentException TranslateCreateOrder(string op, bool isWrite, ApiException<CreateOrderError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateAuthorizeOrder(string op, bool isWrite, ApiException<AuthorizeOrderError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateGetOrder(string op, bool isWrite, ApiException<GetOrderError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateGetAuthorizedPayment(string op, bool isWrite, ApiException<GetAuthorizedPaymentError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            onNoContent: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateReauthorizePayment(string op, bool isWrite, ApiException<ReauthorizePaymentError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            onNoContent: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateCaptureAuthorizedPayment(string op, bool isWrite, ApiException<CaptureAuthorizedPaymentError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            onNoContent: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateVoidPayment(string op, bool isWrite, ApiException<VoidPaymentError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            onNoContent: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateGetCapturedPayment(string op, bool isWrite, ApiException<GetCapturedPaymentError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            onNoContent: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateRefundCapturedPayment(string op, bool isWrite, ApiException<RefundCapturedPaymentError> ex) =>
        ex.Error.Match(
            onError: e => FromPayPalError(op, isWrite, ex.StatusCode, e, ex),
            onNoContent: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateCreatePaymentToken(string op, bool isWrite, ApiException<CreatePaymentTokenError> ex) =>
        ex.Error.Match(
            onErrorPaymentMethodTokens: e => FromVaultError(op, isWrite, ex.StatusCode, e, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateGetPaymentToken(string op, bool isWrite, ApiException<GetPaymentTokenError> ex) =>
        ex.Error.Match(
            onErrorPaymentMethodTokens: e => FromVaultError(op, isWrite, ex.StatusCode, e, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private PaymentException TranslateDeletePaymentToken(string op, bool isWrite, ApiException<DeletePaymentTokenError> ex) =>
        ex.Error.Match(
            onErrorPaymentMethodTokens: e => FromVaultError(op, isWrite, ex.StatusCode, e, ex),
            otherwise: raw => FromRawError(op, isWrite, ex.StatusCode, raw, ex));

    private static PaymentException Unreadable(string operation, string message) =>
        new(PaymentErrorKind.ProviderUnavailable, $"PayPal's reply to the {operation} was incomplete: {message}");

    // ================================================================== mapping

    private static Money ToMoney(PaymentAmount amount) => new() { CurrencyCode = amount.Currency, Value = FormatAmount(amount.Value) };

    internal static string FormatAmount(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    internal static string FormatSearchTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;

    private static decimal? ParseAmount(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static AuthorizationSnapshot ToSnapshot(AuthorizationWithAdditionalData authorization) =>
        new(authorization.Id ?? throw Unreadable("authorization", "PayPal returned an authorization without an id."),
            authorization.Status?.Value ?? "UNKNOWN",
            ParseAmount(authorization.Amount?.Value),
            authorization.Amount?.CurrencyCode,
            ParseTime(authorization.CreateTime),
            ParseTime(authorization.ExpirationTime),
            authorization.StatusDetails?.Reason?.Value);

    private static AuthorizationSnapshot ToSnapshot(PaymentAuthorization authorization) =>
        new(authorization.Id ?? throw Unreadable("authorization", "PayPal returned an authorization without an id."),
            authorization.Status?.Value ?? "UNKNOWN",
            ParseAmount(authorization.Amount?.Value),
            authorization.Amount?.CurrencyCode,
            ParseTime(authorization.CreateTime),
            ParseTime(authorization.ExpirationTime),
            authorization.StatusDetails?.Reason?.Value);

    private static CaptureResult ToCaptureResult(CapturedPayment capture, string fallbackCurrency)
    {
        var id = capture.Id ?? throw Unreadable("capture", "PayPal returned a capture without an id.");
        var breakdown = capture.SellerReceivableBreakdown;
        var gross = ParseAmount(breakdown?.GrossAmount.Value) ?? ParseAmount(capture.Amount?.Value)
            ?? throw Unreadable("capture", $"PayPal returned capture {id} without an amount.");
        return new CaptureResult(
            id,
            capture.Status?.Value ?? "UNKNOWN",
            gross,
            ParseAmount(breakdown?.PaypalFee?.Value),
            ParseAmount(breakdown?.NetAmount?.Value),
            breakdown?.GrossAmount.CurrencyCode ?? capture.Amount?.CurrencyCode ?? fallbackCurrency,
            ParseTime(capture.CreateTime),
            capture.StatusDetails?.Reason?.Value);
    }
}
