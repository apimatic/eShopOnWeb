using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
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

/// <summary>
/// All PayPal Server SDK interaction lives here. Card data is forwarded to PayPal and is
/// never logged or persisted by this class.
/// </summary>
public class PayPalPaymentGateway : IPaymentGateway
{
    private const int TransactionSearchPageSize = 500;
    private const int TransactionSearchMaxPages = 1000;

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalPaymentGateway> _logger;

    public PayPalPaymentGateway(
        PayPalServerSdkClient client,
        PayPalSettings settings,
        ILogger<PayPalPaymentGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<AuthorizeResult> AuthorizeAsync(
        int orderId,
        string requestKey,
        decimal amount,
        string currency,
        CardPaymentDetails? card,
        string? vaultId,
        CancellationToken cancellationToken)
    {
        string? paypalOrderId = null;
        try
        {
            var orderResponse = await _client.Orders.CreateOrder(
                new CreateOrderRequest
                {
                    PayPalRequestId = $"esh-order-{requestKey}",
                    Body = new OrderRequest
                    {
                        Intent = CheckoutPaymentIntent.Authorize,
                        PurchaseUnits =
                        [
                            new PurchaseUnitRequest
                            {
                                Amount = new AmountWithBreakdown
                                {
                                    CurrencyCode = currency,
                                    Value = FormatAmount(amount)
                                },
                                CustomId = orderId.ToString(CultureInfo.InvariantCulture),
                                Description = $"eShop order {orderId}"
                            }
                        ]
                    }
                },
                cancellationToken: cancellationToken);

            paypalOrderId = orderResponse.Id
                ?? throw new PaymentProviderException("PayPal returned an order without an id.");

            var authorizeResponse = await _client.Orders.AuthorizeOrder(
                new AuthorizeOrderRequest
                {
                    Id = paypalOrderId,
                    PayPalRequestId = $"esh-auth-{requestKey}",
                    Prefer = "return=representation",
                    Body = new OrderAuthorizeRequest
                    {
                        PaymentSource = new OrderAuthorizeRequestPaymentSource
                        {
                            Card = BuildCardRequest(card, vaultId)
                        }
                    }
                },
                cancellationToken: cancellationToken);

            return ReadAuthorization(authorizeResponse, paypalOrderId);
        }
        catch (ApiException<CreateOrderError> ex)
        {
            throw FromCreateOrderError(ex);
        }
        catch (ApiException<AuthorizeOrderError> ex)
        {
            throw FromAuthorizeOrderError(ex);
        }
        catch (SdkConnectionException ex) when (paypalOrderId is not null)
        {
            return await SettleAuthorizationAsync(paypalOrderId, ex, cancellationToken);
        }
    }

    public async Task<CaptureResult> CaptureAsync(
        string paypalOrderId,
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Payments.CaptureAuthorizedPayment(
                new CaptureAuthorizedPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = $"esh-capture-{authorizationId}",
                    Prefer = "return=representation",
                    Body = new CaptureRequest
                    {
                        Amount = new Money
                        {
                            CurrencyCode = currency,
                            Value = FormatAmount(amount)
                        },
                        FinalCapture = true
                    }
                },
                cancellationToken: cancellationToken);

            return ReadCapture(response, amount);
        }
        catch (ApiException<CaptureAuthorizedPaymentError> ex)
        {
            if (ex.Error.TryGetError(out var error)
                && string.Equals(error.Name, "AUTHORIZATION_ALREADY_CAPTURED", StringComparison.OrdinalIgnoreCase))
            {
                return await SettleCaptureAsync(paypalOrderId, amount, ex, cancellationToken);
            }

            throw FromCaptureError(ex);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleCaptureAsync(paypalOrderId, amount, ex, cancellationToken);
        }
    }

    public async Task<ReauthorizeResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Payments.ReauthorizePayment(
                new ReauthorizePaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = $"esh-reauth-{authorizationId}",
                    Prefer = "return=representation",
                    Body = new ReauthorizeRequest
                    {
                        Amount = new Money
                        {
                            CurrencyCode = currency,
                            Value = FormatAmount(amount)
                        }
                    }
                },
                cancellationToken: cancellationToken);

            return new ReauthorizeResult(
                response.Id ?? authorizationId,
                response.Status?.Value ?? "UNKNOWN",
                ParseDate(response.ExpirationTime));
        }
        catch (ApiException<ReauthorizePaymentError> ex)
        {
            throw FromReauthorizeError(ex);
        }
    }

    public async Task<VoidResult> VoidAsync(string authorizationId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Payments.VoidPayment(
                new VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = $"esh-void-{authorizationId}",
                    Prefer = "return=representation"
                },
                cancellationToken: cancellationToken);

            return new VoidResult(response.Status?.Value ?? "VOIDED");
        }
        catch (ApiException<VoidPaymentError> ex)
        {
            if (ex.Error.TryGetError(out var error)
                && string.Equals(error.Name, "AUTHORIZATION_ALREADY_VOIDED", StringComparison.OrdinalIgnoreCase))
            {
                return new VoidResult("VOIDED");
            }

            throw FromVoidError(ex);
        }
        catch (SdkConnectionException ex)
        {
            return await SettleVoidAsync(authorizationId, ex, cancellationToken);
        }
    }

    public async Task<RefundResult> RefundAsync(
        string captureId,
        decimal? amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (idempotencyKey.Length > 108)
        {
            throw new ArgumentException("The idempotency key must be 108 characters or fewer.", nameof(idempotencyKey));
        }

        var body = new RefundRequest
        {
            CustomId = idempotencyKey,
            Amount = amount.HasValue
                ? new Money { CurrencyCode = currency, Value = FormatAmount(amount.Value) }
                : null
        };

        var providerRequestId = BuildRefundRequestId(captureId, idempotencyKey);

        try
        {
            var response = await RefundCoreAsync(captureId, providerRequestId, body, cancellationToken);
            return ReadRefund(response, amount ?? 0m);
        }
        catch (ApiException<RefundCapturedPaymentError> ex)
        {
            throw FromRefundError(ex);
        }
        catch (SdkConnectionException ex)
        {
            // PayPal stores the PayPal-Request-Id for 45 days. Re-sending the same key is the
            // provider's idempotent path and settles whether the first attempt landed.
            _logger.LogWarning(ex,
                "Refund for capture {CaptureId} had an unknown outcome; retrying with the same request id.",
                captureId);

            try
            {
                var response = await RefundCoreAsync(captureId, providerRequestId, body, cancellationToken);
                return ReadRefund(response, amount ?? 0m);
            }
            catch (ApiException<RefundCapturedPaymentError> retryEx)
            {
                throw FromRefundError(retryEx);
            }
            catch (SdkException retryEx)
            {
                throw new PaymentProviderException(
                    "PayPal did not confirm the refund; the outcome is unknown. Reconcile before retrying.",
                    innerException: retryEx);
            }
        }
    }

    public async Task<SavedCardResult> SaveCardAsync(
        string buyerId,
        CardPaymentDetails card,
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Creating PayPal setup token for buyer {BuyerId}.", buyerId);

            var setup = await _client.Vault.CreateSetupToken(
                new CreateSetupTokenRequest
                {
                    PayPalRequestId = $"esh-setup-{Guid.NewGuid():N}",
                    Body = new SetupTokenRequest
                    {
                        PaymentSource = new SetupTokenRequestPaymentSource
                        {
                            Card = new SetupTokenRequestCard
                            {
                                Name = card.Name,
                                Number = card.Number,
                                Expiry = card.Expiry,
                                SecurityCode = card.SecurityCode,
                                BillingAddress = BuildBillingAddress(card),
                                VerificationMethod = VaultCardVerificationMethod.ScaWhenRequired,
                                ExperienceContext = _settings.ReturnUrl is null && _settings.CancelUrl is null
                                    ? null
                                    : new VaultCardExperienceContext
                                    {
                                        ReturnUrl = _settings.ReturnUrl,
                                        CancelUrl = _settings.CancelUrl,
                                        UserAction = VaultUserAction.Continue
                                    }
                            }
                        }
                    }
                },
                cancellationToken: cancellationToken);

            ThrowIfChallenge(setup.Status, setup.Links, "saving this card");

            if (string.IsNullOrWhiteSpace(setup.Id))
            {
                throw new PaymentProviderException("PayPal returned a setup token without an id.");
            }

            _logger.LogInformation("Created PayPal setup token {SetupTokenId} with status {Status}.",
                setup.Id, setup.Status?.Value);

            var token = await _client.Vault.CreatePaymentToken(
                new CreatePaymentTokenRequest
                {
                    PayPalRequestId = $"esh-token-{Guid.NewGuid():N}",
                    Body = new PaymentTokenRequest
                    {
                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Token = new VaultTokenRequest
                            {
                                Id = setup.Id,
                                Type = VaultTokenRequestType.SetupToken
                            }
                        }
                    }
                },
                cancellationToken: cancellationToken);

            if (string.IsNullOrWhiteSpace(token.Id))
            {
                throw new PaymentProviderException("PayPal returned a payment token without an id.");
            }

            _logger.LogInformation("Created PayPal payment token {PaymentTokenId}.", token.Id);

            var cardResponse = token.PaymentSource?.Card;
            return new SavedCardResult(
                token.Id,
                cardResponse?.Brand?.Value,
                cardResponse?.LastDigits,
                cardResponse?.Expiry);
        }
        catch (ApiException<CreateSetupTokenError> ex)
        {
            throw FromSetupTokenError(ex);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            throw FromPaymentTokenError(ex);
        }
    }

    public async Task DeleteSavedCardAsync(string vaultId, CancellationToken cancellationToken)
    {
        try
        {
            await _client.Vault.DeletePaymentToken(
                new DeletePaymentTokenRequest { Id = vaultId },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            throw FromDeleteTokenError(ex);
        }
    }

    public async Task<TransactionSearchResult> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string currency,
        CancellationToken cancellationToken)
    {
        var transactions = new List<PayPalTransaction>();
        var pagesRead = 0;
        var totalPages = 0;
        var truncated = false;

        foreach (var (chunkStart, chunkEnd) in ChunkRange(from, to))
        {
            var page = 1;
            while (true)
            {
                SearchResponse response;
                try
                {
                    response = await _client.TransactionSearch.SearchTransactions(
                        new SearchTransactionsRequest
                        {
                            StartDate = FormatRfc3339(chunkStart),
                            EndDate = FormatRfc3339(chunkEnd),
                            PageSize = TransactionSearchPageSize,
                            Page = page,
                            Fields = "transaction_info",
                            BalanceAffectingRecordsOnly = "Y",
                            TransactionCurrency = currency
                        },
                        cancellationToken: cancellationToken);
                }
                catch (ApiException<RawError> ex)
                {
                    throw FromRawError(ex.Error, ex);
                }

                pagesRead++;
                totalPages = Math.Max(totalPages, response.TotalPages ?? page);

                if (response.TransactionDetails is not null)
                {
                    foreach (var detail in response.TransactionDetails)
                    {
                        var info = detail.TransactionInfo;
                        if (info is null)
                        {
                            continue;
                        }

                        transactions.Add(new PayPalTransaction(
                            info.TransactionId,
                            info.PaypalReferenceId,
                            info.PaypalReferenceIdType?.Value,
                            info.TransactionEventCode,
                            info.TransactionStatus,
                            ParseAmount(info.TransactionAmount?.Value),
                            ParseAmount(info.FeeAmount?.Value),
                            info.TransactionAmount?.CurrencyCode ?? currency,
                            ParseDate(info.TransactionInitiationDate),
                            info.InvoiceId,
                            info.CustomField));
                    }
                }

                if (response.TotalPages is not null && page >= response.TotalPages.Value)
                {
                    break;
                }

                if (response.TotalPages is null
                    && (response.TransactionDetails is null
                        || response.TransactionDetails.Count < TransactionSearchPageSize))
                {
                    break;
                }

                if (pagesRead >= TransactionSearchMaxPages)
                {
                    truncated = true;
                    break;
                }

                page++;
            }

            if (truncated)
            {
                break;
            }
        }

        return new TransactionSearchResult(transactions, truncated, pagesRead, totalPages);
    }

    private Task<Refund> RefundCoreAsync(
        string captureId,
        string providerRequestId,
        RefundRequest body,
        CancellationToken cancellationToken)
    {
        return _client.Payments.RefundCapturedPayment(
            new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = providerRequestId,
                Prefer = "return=representation",
                Body = body
            },
            cancellationToken: cancellationToken);
    }

    private static string BuildRefundRequestId(string captureId, string idempotencyKey)
    {
        var candidate = $"esh-refund-{captureId}-{idempotencyKey}";
        if (candidate.Length <= 108)
        {
            return candidate;
        }

        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant();
        return $"esh-refund-{captureId}-{hash[..32]}";
    }

    private static AuthorizeResult ReadAuthorization(OrderAuthorizeResponse response, string paypalOrderId)
    {
        ThrowIfChallenge(response.Status, response.Links, "authorizing this payment");

        var authorization = response.PurchaseUnits?
            .SelectMany(p => p.Payments?.Authorizations ?? [])
            .FirstOrDefault();

        if (authorization?.Id is null)
        {
            throw new PaymentProviderException(
                "PayPal did not return an authorization. The payment may require shopper approval.",
                requiresShopperAction: response.Status == OrderStatus.PayerActionRequired);
        }

        return new AuthorizeResult(
            paypalOrderId,
            authorization.Id,
            authorization.Status?.Value ?? "UNKNOWN",
            ParseDate(authorization.ExpirationTime));
    }

    private async Task<AuthorizeResult> SettleAuthorizationAsync(
        string paypalOrderId,
        SdkConnectionException original,
        CancellationToken cancellationToken)
    {
        try
        {
            var order = await _client.Orders.GetOrder(
                new GetOrderRequest { Id = paypalOrderId },
                cancellationToken: cancellationToken);

            var authorization = order.PurchaseUnits?
                .SelectMany(p => p.Payments?.Authorizations ?? [])
                .FirstOrDefault();

            if (authorization?.Id is not null)
            {
                return new AuthorizeResult(
                    paypalOrderId,
                    authorization.Id,
                    authorization.Status?.Value ?? "UNKNOWN",
                    ParseDate(authorization.ExpirationTime));
            }
        }
        catch (SdkException)
        {
            // Fall through to the unknown-outcome error below.
        }

        throw new PaymentProviderException(
            "PayPal did not confirm the authorization; the outcome is unknown. Retry the payment.",
            innerException: original);
    }

    private static CaptureResult ReadCapture(CapturedPayment response, decimal requestedAmount)
    {
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentProviderException("PayPal returned a capture without an id.");
        }

        var captured = ParseAmountOrNull(response.Amount?.Value) ?? requestedAmount;
        var fee = ParseAmountOrNull(response.SellerReceivableBreakdown?.PaypalFee?.Value) ?? 0m;
        var net = ParseAmountOrNull(response.SellerReceivableBreakdown?.NetAmount?.Value) ?? (captured - fee);

        return new CaptureResult(
            response.Id,
            response.Status?.Value ?? "UNKNOWN",
            captured,
            fee,
            net);
    }

    private async Task<CaptureResult> SettleCaptureAsync(
        string paypalOrderId,
        decimal requestedAmount,
        Exception original,
        CancellationToken cancellationToken)
    {
        try
        {
            var order = await _client.Orders.GetOrder(
                new GetOrderRequest { Id = paypalOrderId },
                cancellationToken: cancellationToken);

            var capture = order.PurchaseUnits?
                .SelectMany(p => p.Payments?.Captures ?? [])
                .FirstOrDefault();

            if (capture?.Id is not null)
            {
                var captured = ParseAmountOrNull(capture.Amount?.Value) ?? requestedAmount;
                var fee = ParseAmountOrNull(capture.SellerReceivableBreakdown?.PaypalFee?.Value) ?? 0m;
                var net = ParseAmountOrNull(capture.SellerReceivableBreakdown?.NetAmount?.Value) ?? (captured - fee);

                return new CaptureResult(capture.Id, capture.Status?.Value ?? "UNKNOWN", captured, fee, net);
            }
        }
        catch (SdkException)
        {
            // Fall through to the unknown-outcome error below.
        }

        throw new PaymentProviderException(
            "PayPal did not confirm the capture; the outcome is unknown. Reconcile before retrying.",
            innerException: original);
    }

    private async Task<VoidResult> SettleVoidAsync(
        string authorizationId,
        SdkConnectionException original,
        CancellationToken cancellationToken)
    {
        try
        {
            var authorization = await _client.Payments.GetAuthorizedPayment(
                new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId },
                cancellationToken: cancellationToken);

            if (authorization.Status == AuthorizationStatus.Voided)
            {
                return new VoidResult(AuthorizationStatus.Voided.Value);
            }
        }
        catch (SdkException)
        {
            // Fall through to the unknown-outcome error below.
        }

        throw new PaymentProviderException(
            "PayPal did not confirm the void; the outcome is unknown. Reconcile before retrying.",
            innerException: original);
    }

    private static RefundResult ReadRefund(Refund response, decimal requestedAmount)
    {
        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new PaymentProviderException("PayPal returned a refund without an id.");
        }

        return new RefundResult(
            response.Id,
            response.Status?.Value ?? "UNKNOWN",
            ParseAmountOrNull(response.Amount?.Value) ?? requestedAmount);
    }

    private static void ThrowIfChallenge(
        PaymentTokenStatus? status,
        IReadOnlyList<LinkDescription>? links,
        string action)
    {
        if (status == PaymentTokenStatus.PayerActionRequired || HasPayerAction(links))
        {
            throw new PaymentProviderException(
                $"PayPal requires the shopper to approve {action} in a browser (3DS/SCA). " +
                "This integration does not implement a browser approval round-trip.",
                providerCode: "PAYER_ACTION_REQUIRED",
                requiresShopperAction: true);
        }
    }

    private static void ThrowIfChallenge(
        OrderStatus? status,
        IReadOnlyList<LinkDescription>? links,
        string action)
    {
        if (status == OrderStatus.PayerActionRequired || HasPayerAction(links))
        {
            throw new PaymentProviderException(
                $"PayPal requires the shopper to approve {action} in a browser (3DS/SCA). " +
                "This integration does not implement a browser approval round-trip.",
                providerCode: "PAYER_ACTION_REQUIRED",
                requiresShopperAction: true);
        }
    }

    private static bool HasPayerAction(IReadOnlyList<LinkDescription>? links)
    {
        return links is not null
               && links.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase));
    }

    private static CardRequest BuildCardRequest(CardPaymentDetails? card, string? vaultId)
    {
        if (!string.IsNullOrWhiteSpace(vaultId))
        {
            return new CardRequest
            {
                VaultId = vaultId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.OneTime,
                    Usage = StoredPaymentSourceUsageType.Subsequent
                }
            };
        }

        if (card is null)
        {
            throw new ArgumentException("Card details or a saved payment method are required.");
        }

        return new CardRequest
        {
            Name = card.Name,
            Number = card.Number,
            Expiry = card.Expiry,
            SecurityCode = card.SecurityCode,
            BillingAddress = BuildBillingAddress(card)
        };
    }

    private static Address? BuildBillingAddress(CardPaymentDetails card)
    {
        if (string.IsNullOrWhiteSpace(card.Street)
            && string.IsNullOrWhiteSpace(card.City)
            && string.IsNullOrWhiteSpace(card.ZipCode)
            && string.IsNullOrWhiteSpace(card.Country))
        {
            return null;
        }

        return new Address
        {
            AddressLine1 = card.Street,
            AdminArea2 = card.City,
            AdminArea1 = card.State,
            PostalCode = card.ZipCode,
            CountryCode = string.IsNullOrWhiteSpace(card.Country) ? "US" : card.Country!
        };
    }

    private static IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> ChunkRange(
        DateTimeOffset from,
        DateTimeOffset to)
    {
        var cursor = from;
        while (cursor < to)
        {
            var end = cursor.AddDays(30);
            if (end > to)
            {
                end = to;
            }

            yield return (cursor, end);
            cursor = end;
        }
    }

    private static string FormatAmount(decimal amount) =>
        amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static decimal ParseAmount(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m;

    private static decimal? ParseAmountOrNull(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private static string FormatRfc3339(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static PaymentProviderException FromCreateOrderError(ApiException<CreateOrderError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return FromError(error, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("creating the PayPal order", ex);
    }

    private static PaymentProviderException FromAuthorizeOrderError(ApiException<AuthorizeOrderError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return FromError(error, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("authorizing the payment", ex);
    }

    private static PaymentProviderException FromCaptureError(ApiException<CaptureAuthorizedPaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return FromError(error, ex);
        }

        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return FromRawError(noContent, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("capturing the payment", ex);
    }

    private static PaymentProviderException FromReauthorizeError(ApiException<ReauthorizePaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return FromError(error, ex);
        }

        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return FromRawError(noContent, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("renewing the authorization", ex);
    }

    private static PaymentProviderException FromVoidError(ApiException<VoidPaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return FromError(error, ex);
        }

        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return FromRawError(noContent, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("voiding the authorization", ex);
    }

    private static PaymentProviderException FromRefundError(ApiException<RefundCapturedPaymentError> ex)
    {
        if (ex.Error.TryGetError(out var error))
        {
            return FromError(error, ex);
        }

        if (ex.Error.TryGetNoContent(out var noContent))
        {
            return FromRawError(noContent, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("refunding the capture", ex);
    }

    private static PaymentProviderException FromSetupTokenError(ApiException<CreateSetupTokenError> ex)
    {
        if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
        {
            return FromTokenError(error, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("saving the card", ex);
    }

    private static PaymentProviderException FromPaymentTokenError(ApiException<CreatePaymentTokenError> ex)
    {
        if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
        {
            return FromTokenError(error, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("saving the card", ex);
    }

    private static PaymentProviderException FromDeleteTokenError(ApiException<DeletePaymentTokenError> ex)
    {
        if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
        {
            return FromTokenError(error, ex);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return FromRawError(raw, ex);
        }

        return UnknownError("deleting the saved card", ex);
    }

    private static PaymentProviderException FromError(Error error, ApiException ex)
    {
        var details = error.Details is null
            ? null
            : string.Join("; ", error.Details.Select(d =>
                $"{d.Issue}{(string.IsNullOrWhiteSpace(d.Field) ? string.Empty : $" ({d.Field})")}: {d.Description}"));

        var message = string.IsNullOrWhiteSpace(details) ? error.Message : $"{error.Message} [{details}]";

        return new(
            message,
            (int)ex.StatusCode,
            error.Name,
            error.DebugId,
            false,
            ex);
    }

    private static PaymentProviderException FromTokenError(ErrorPaymentMethodTokens error, ApiException ex)
    {
        var details = error.Details is null
            ? null
            : string.Join("; ", error.Details.Select(d =>
                $"{d.Issue}{(string.IsNullOrWhiteSpace(d.Field) ? string.Empty : $" ({d.Field})")}: {d.Description}"));

        var message = string.IsNullOrWhiteSpace(details) ? error.Message : $"{error.Message} [{details}]";

        return new(
            message,
            (int)ex.StatusCode,
            error.Name,
            error.DebugId,
            false,
            ex);
    }

    private static PaymentProviderException FromRawError(RawError raw, ApiException ex) =>
        new(
            raw.ReadAsString(),
            (int)raw.StatusCode,
            null,
            null,
            false,
            ex);

    private static PaymentProviderException UnknownError(string action, ApiException ex) =>
        new(
            $"PayPal returned an unexpected error while {action}.",
            (int)ex.StatusCode,
            null,
            null,
            false,
            ex);
}
