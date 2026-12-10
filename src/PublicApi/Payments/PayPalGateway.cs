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
/// Every PayPal interaction of the application goes through the paypal-server-sdk client here.
/// One catch ladder for every call: caller-safe <see cref="PaymentException"/>s, PayPal's debug id logged,
/// card data never logged. The whole call (all attempts and the token request) is bounded by <see cref="Budget"/>.
/// </summary>
public sealed class PayPalGateway : IPayPalGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.NormalizedCurrency;

    // ---------------------------------------------------------------- orders

    public async Task<string> CreateOrderAsync(string reference, decimal amount, string requestId, CancellationToken ct)
    {
        var order = await Call("CreateOrder", t => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits = new[]
                {
                    new PurchaseUnitRequest
                    {
                        ReferenceId = "default",
                        CustomId = reference,
                        Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Money(amount) },
                    },
                },
            },
        }, cancellationToken: t), ct);
        return order.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return an order id.", PaymentOutcome.Unknown);
    }

    public async Task<AuthorizeResult> AuthorizeOrderAsync(string payPalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var cardRequest = vaultId != null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = new Address
                {
                    CountryCode = card.BillingCountryCode,
                    PostalCode = card.BillingPostalCode,
                    AddressLine1 = card.BillingAddressLine1,
                    AdminArea2 = card.BillingCity,
                    AdminArea1 = card.BillingState,
                },
            };

        var response = await Call("AuthorizeOrder", t => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest
            {
                PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest },
            },
        }, cancellationToken: t), ct);

        var status = response.Status?.ToString() ?? string.Empty;
        var payerAction = status == OrderStatus.PayerActionRequired.ToString()
            || (response.Links?.Any(l => string.Equals(l.Rel, "payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
        var auth = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return new AuthorizeResult(status, payerAction, auth == null ? null : ToInfo(auth.Id, auth.Status, auth.Amount, auth.CreateTime, auth.ExpirationTime));
    }

    public async Task<AuthorizationInfo?> FindOrderAuthorizationAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Call("GetOrder", t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t), ct);
        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return auth == null ? null : ToInfo(auth.Id, auth.Status, auth.Amount, auth.CreateTime, auth.ExpirationTime);
    }

    public async Task<CaptureInfo?> FindOrderCaptureAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Call("GetOrder", t => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: t), ct);
        var cap = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        return cap?.Id == null ? null : await GetCaptureAsync(cap.Id, ct);
    }

    // -------------------------------------------------------------- payments

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Call("GetAuthorizedPayment", t => _client.Payments.GetAuthorizedPayment(
            new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: t), ct);
        return ToInfo(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Call("ReauthorizePayment", t => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest(),
        }, cancellationToken: t), ct);
        // a minimal reply may omit the new expiry: re-read the authorization for the truth
        return a.ExpirationTime == null ? await GetAuthorizationAsync(authorizationId, ct)
            : ToInfo(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        var c = await Call("CaptureAuthorizedPayment", t => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest
            {
                Amount = new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = Money(amount) },
                FinalCapture = true,
            },
        }, cancellationToken: t), ct);
        var info = ToInfo(c);
        // a null breakdown is "not reported", never a zero fee: fetch the full capture
        return info.Fee == null || info.Net == null ? await GetCaptureAsync(info.Id, ct) : info;
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Call("GetCapturedPayment", t => _client.Payments.GetCapturedPayment(
            new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: t), ct);
        return ToInfo(c);
    }

    public async Task<AuthorizationInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var a = await Call("VoidPayment", t => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
        }, cancellationToken: t), ct);
        return ToInfo(a.Id ?? authorizationId, a.Status ?? AuthorizationStatus.Voided, a.Amount, a.CreateTime, a.ExpirationTime);
    }

    public async Task<RefundInfo> RefundAsync(string captureId, decimal? amount, string requestId, CancellationToken ct)
    {
        var r = await Call("RefundCapturedPayment", t => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest
            {
                Amount = amount == null ? null : new PayPalServerSdk.Models.Money { CurrencyCode = Currency, Value = Money(amount.Value) },
            },
        }, cancellationToken: t), ct);
        return new RefundInfo(
            r.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a refund id.", PaymentOutcome.Unknown),
            r.Status?.ToString() ?? "PENDING",
            ParseMoney(r.Amount?.Value));
    }

    // ----------------------------------------------------------------- vault

    public async Task<VaultedCard> VaultCardAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct)
    {
        var setup = await Call("CreateSetupToken", t => _client.Vault.CreateSetupToken(new CreateSetupTokenRequest
        {
            PayPalRequestId = requestId + "-s",
            Body = new SetupTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new SetupTokenRequestPaymentSource
                {
                    Card = new SetupTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = new Address
                        {
                            CountryCode = card.BillingCountryCode,
                            PostalCode = card.BillingPostalCode,
                            AddressLine1 = card.BillingAddressLine1,
                            AdminArea2 = card.BillingCity,
                            AdminArea1 = card.BillingState,
                        },
                    },
                },
            },
        }, cancellationToken: t), ct);

        if (setup.Status == PaymentTokenStatus.PayerActionRequired || string.IsNullOrEmpty(setup.Id))
            throw new PaymentException(422, "payer_action_required",
                "PayPal requires the shopper to approve this card in a browser, which this API does not support.");

        var token = await Call("CreatePaymentToken", t => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId + "-p",
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Token = new VaultTokenRequest { Id = setup.Id!, Type = VaultTokenRequestType.SetupToken },
                },
            },
        }, cancellationToken: t), ct);

        var vaultId = token.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a saved-card id.", PaymentOutcome.Unknown);
        var c = token.PaymentSource?.Card;
        var sc = setup.PaymentSource?.Card;
        var last4 = c?.LastDigits ?? sc?.LastDigits ?? (card.Number.Length >= 4 ? card.Number[^4..] : "");
        return new VaultedCard(vaultId, (c?.Brand ?? sc?.Brand)?.ToString() ?? "CARD", last4, c?.Expiry ?? sc?.Expiry ?? card.Expiry);
    }

    public async Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await Call<int>("DeletePaymentToken", async t =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = vaultId }, cancellationToken: t);
                return 0;
            }, ct);
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 404)
        {
            // already gone
        }
    }

    public async Task<bool> VaultedCardExistsAsync(string vaultId, CancellationToken ct)
    {
        try
        {
            await Call("GetPaymentToken", t => _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = vaultId }, cancellationToken: t), ct);
            return true;
        }
        catch (PaymentException ex) when (ex.ProviderStatus == 404)
        {
            return false;
        }
    }

    // ---------------------------------------------------- transaction search

    public async Task<SearchPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct)
    {
        const string fmt = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        var r = await Call("SearchTransactions", t => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = from.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
            EndDate = to.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
            Page = page,
            PageSize = pageSize,
            Fields = "transaction_info",
        }, cancellationToken: t), ct);

        var items = (r.TransactionDetails ?? Array.Empty<TransactionDetails>())
            .Select(d => d.TransactionInfo)
            .Where(i => i?.TransactionId != null)
            .Select(i => new SearchedTransaction(
                i!.TransactionId!, i.TransactionEventCode, i.TransactionStatus,
                ParseMoney(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode,
                ParseMoney(i.FeeAmount?.Value),
                DateTimeOffset.TryParse(i.TransactionInitiationDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null,
                i.PaypalReferenceId, i.InvoiceId, i.CustomField))
            .ToList();
        return new SearchPage(r.Page ?? page, r.TotalPages ?? 0, items);
    }

    // ----------------------------------------------------------- plumbing

    private async Task<T> Call<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError("PayPal {Operation} returned an unreadable body (HTTP {Status}).", operation, status);
            return status is >= 200 and < 300
                ? throw new PaymentException(502, "paypal_unreadable_response", "PayPal answered but the answer could not be read; the outcome is unknown.", PaymentOutcome.Unknown, inner: ex) { ProviderStatus = status }
                : throw new PaymentException(MapStatus(status), "paypal_error", "PayPal rejected the request.", PaymentOutcome.Refused, inner: ex) { ProviderStatus = status };
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var (name, message, debugId) = Describe(ex);
            _logger.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} debug_id={DebugId}", operation, status, name, debugId);
            var unknown = status >= 500 || status == 408;
            throw new PaymentException(MapStatus(status), name ?? "paypal_error", message ?? $"PayPal answered HTTP {status}.",
                unknown ? PaymentOutcome.Unknown : PaymentOutcome.Refused, debugId, ex) { ProviderStatus = status };
        }
        catch (SdkConnectionException ex)   // includes SdkTimeoutException
        {
            _logger.LogError("PayPal {Operation} got no usable answer: {Type}", operation, ex.GetType().Name);
            throw new PaymentException(504, "paypal_unreachable", "PayPal did not answer in time; the outcome is unknown.", PaymentOutcome.Unknown, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal {Operation}: the merchant credentials are missing or were rejected.", operation);
            throw new PaymentException(502, "paypal_auth", "The payment provider is unavailable.", PaymentOutcome.Refused, inner: ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("PayPal {Operation} exceeded the {Budget}s call budget.", operation, Budget.TotalSeconds);
            throw new PaymentException(504, "paypal_timeout", "PayPal did not answer in time; the outcome is unknown.", PaymentOutcome.Unknown);
        }
    }

    /// <summary>Caller-actionable PayPal statuses pass through; our credentials/quota/upstream faults are a 502.</summary>
    private static int MapStatus(int providerStatus) => providerStatus switch
    {
        400 or 409 or 422 => providerStatus,
        _ => 502,
    };

    private static (string? Name, string? Message, string? DebugId) Describe(ApiException ex)
    {
        static (string?, string?, string?) Fmt(Error? e) => e == null ? (null, null, null)
            : (e.Name, Join(e.Message, e.Details?.FirstOrDefault()?.Issue, e.Details?.FirstOrDefault()?.Description), e.DebugId);
        static (string?, string?, string?) FmtV(ErrorPaymentMethodTokens? e) => e == null ? (null, null, null)
            : (e.Name, Join(e.Message, e.Details?.FirstOrDefault()?.Issue, null), e.DebugId);

        return ex switch
        {
            ApiException<CreateOrderError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<AuthorizeOrderError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<GetOrderError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<GetAuthorizedPaymentError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<ReauthorizePaymentError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<CaptureAuthorizedPaymentError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<GetCapturedPaymentError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<VoidPaymentError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<RefundCapturedPaymentError> a => Fmt(a.Error.TryGetError(out var e) ? e : null),
            ApiException<CreateSetupTokenError> a => FmtV(a.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null),
            ApiException<CreatePaymentTokenError> a => FmtV(a.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null),
            ApiException<GetPaymentTokenError> a => FmtV(a.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null),
            ApiException<DeletePaymentTokenError> a => FmtV(a.Error.TryGetErrorPaymentMethodTokens(out var e) ? e : null),
            _ => (null, null, null),
        };
    }

    private static string Join(params string?[] parts) => string.Join(" — ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    private static AuthorizationInfo ToInfo(string? id, AuthorizationStatus? status, PayPalServerSdk.Models.Money? amount, string? created, string? expires)
        => new(id ?? string.Empty, status?.ToString() ?? string.Empty, ParseMoney(amount?.Value), amount?.CurrencyCode, ParseTime(created), ParseTime(expires));

    private static CaptureInfo ToInfo(CapturedPayment c)
    {
        var b = c.SellerReceivableBreakdown;
        return new CaptureInfo(c.Id ?? string.Empty, c.Status?.ToString() ?? string.Empty,
            ParseMoney(b?.GrossAmount?.Value) ?? ParseMoney(c.Amount?.Value), ParseMoney(b?.PaypalFee?.Value), ParseMoney(b?.NetAmount?.Value),
            c.Amount?.CurrencyCode, ParseTime(c.CreateTime));
    }

    private static DateTimeOffset? ParseTime(string? s)
        => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static decimal? ParseMoney(string? s)
        => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private string Money(decimal amount)
    {
        var digits = Currency is "JPY" or "HUF" or "TWD" ? 0 : 2;
        return Math.Round(amount, digits, MidpointRounding.AwayFromZero).ToString("F" + digits, CultureInfo.InvariantCulture);
    }
}
