using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PpOrders = PayPalServerSdk.Requests.Orders;
using PpPayments = PayPalServerSdk.Requests.Payments;
using PpVault = PayPalServerSdk.Requests.Vault;
using PpSearch = PayPalServerSdk.Requests.TransactionSearch;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalMoney
{
    private static readonly HashSet<string> ZeroDecimal = new(StringComparer.OrdinalIgnoreCase) { "JPY", "HUF", "TWD" };

    public static int Exponent(string currency) => ZeroDecimal.Contains(currency) ? 0 : 2;

    public static decimal Round(decimal amount, string currency) =>
        Math.Round(amount, Exponent(currency), MidpointRounding.AwayFromZero);

    public static string Format(decimal amount, string currency) =>
        Round(amount, currency).ToString("F" + Exponent(currency), CultureInfo.InvariantCulture);

    public static decimal? Parse(Money? money) =>
        money?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static decimal? Parse(MoneyTransactionSearch? money) =>
        money?.Value is { } v && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}

/// <summary>
/// The single class that calls the PayPal Server SDK. Every write is sent once (retries off) on its own time budget,
/// reads keep the client's retries. Card data passes through here in memory only.
/// </summary>
public sealed class PayPalGateway : IPayPalGateway
{
    // Every write: the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private const string Representation = "return=representation";

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalSettings> settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.CallBudgetSeconds);

    // ---------------------------------------------------------------- Orders

    public Task<string> CreateOrderAsync(decimal amount, string currency, string customId, string requestId) =>
        Write("CreateOrder", async ct =>
        {
            var order = await _client.Orders.CreateOrder(new PpOrders.CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) }
                        }
                    ]
                }
            }, SendOnce, ct);
            return order.Id ?? throw new PayPalException(PayPalFailureKind.Unknown, "PayPal returned an order without an id.");
        }, (CreateOrderError e) => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<AuthorizeOutcome> AuthorizeOrderAsync(string payPalOrderId, CardDetails? card, string? vaultId, string requestId) =>
        Write("AuthorizeOrder", async ct =>
        {
            var cardRequest = vaultId is not null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest
                {
                    Name = card!.NameOnCard,
                    Number = card.Number,
                    Expiry = $"{card.ExpiryYear:D4}-{card.ExpiryMonth:D2}",
                    SecurityCode = card.SecurityCode,
                    BillingAddress = ToAddress(card.Billing)
                };

            var response = await _client.Orders.AuthorizeOrder(new PpOrders.AuthorizeOrderRequest
            {
                Id = payPalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest }
                }
            }, SendOnce, ct);

            var challenge = response.Status is { } s && s == OrderStatus.PayerActionRequired;
            var auth = response.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            var cardInfo = response.PaymentSource?.Card;
            return new AuthorizeOutcome(
                response.Status?.Value ?? string.Empty,
                challenge,
                auth is null ? null : ToAuth(auth.Id, auth.Status, auth.Amount, auth.CreateTime, auth.ExpirationTime),
                cardInfo?.Brand?.Value,
                cardInfo?.LastDigits);
        }, (AuthorizeOrderError e) => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<PayPalOrderSnapshot> GetOrderAsync(string payPalOrderId, CancellationToken ct = default) =>
        Read("GetOrder", async token =>
        {
            var order = await _client.Orders.GetOrder(new PpOrders.GetOrderRequest { Id = payPalOrderId }, cancellationToken: token);
            var payments = order.PurchaseUnits?.FirstOrDefault()?.Payments;
            return new PayPalOrderSnapshot(
                order.Id ?? payPalOrderId,
                order.Status?.Value ?? string.Empty,
                (payments?.Authorizations ?? []).Select(a => ToAuth(a.Id, a.Status, a.Amount, a.CreateTime, a.ExpirationTime)).ToList(),
                (payments?.Captures ?? []).Select(c => new PayPalCapture(c.Id ?? "", c.Status?.Value ?? "",
                    PayPalMoney.Parse(c.Amount), PayPalMoney.Parse(c.SellerReceivableBreakdown?.PaypalFee),
                    PayPalMoney.Parse(c.SellerReceivableBreakdown?.NetAmount), c.CustomId)).ToList(),
                (payments?.Refunds ?? []).Select(r => new PayPalRefundInfo(r.Id ?? "", r.Status?.Value ?? "",
                    PayPalMoney.Parse(r.Amount), r.CustomId)).ToList());
        }, (GetOrderError e) => e.TryGetError(out var b) ? Describe(b) : null, ct);

    // -------------------------------------------------------------- Payments

    public Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default) =>
        Read("GetAuthorizedPayment", async token =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(
                new PpPayments.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: token);
            return ToAuth(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
        }, (GetAuthorizedPaymentError e) => e.TryGetError(out var b) ? Describe(b) : null, ct);

    public Task<PayPalCapture> CaptureAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken budget = default) =>
        Write("CaptureAuthorizedPayment", async ct =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new PpPayments.CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) },
                    FinalCapture = true
                }
            }, SendOnce, ct);
            return ToCapture(c);
        }, (CaptureAuthorizedPaymentError e) => e.TryGetError(out var b) ? Describe(b) : null, budget);

    public Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken ct = default) =>
        Read("GetCapturedPayment", async token =>
            ToCapture(await _client.Payments.GetCapturedPayment(new PpPayments.GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: token)),
            (GetCapturedPaymentError e) => e.TryGetError(out var b) ? Describe(b) : null, ct);

    public Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken budget = default) =>
        Write("ReauthorizePayment", async ct =>
        {
            var a = await _client.Payments.ReauthorizePayment(new PpPayments.ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = new Money { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) } }
            }, SendOnce, ct);
            return ToAuth(a.Id ?? authorizationId, a.Status, a.Amount, a.CreateTime, a.ExpirationTime);
        }, (ReauthorizePaymentError e) => e.TryGetError(out var b) ? Describe(b) : null, budget);

    public async Task VoidAsync(string authorizationId, string requestId)
    {
        try
        {
            await Write("VoidPayment", async ct =>
            {
                await _client.Payments.VoidPayment(new PpPayments.VoidPaymentRequest
                {
                    AuthorizationId = authorizationId,
                    PayPalRequestId = requestId
                }, SendOnce, ct);
                return true;
            }, (VoidPaymentError e) => e.TryGetError(out var b) ? Describe(b) : null);
        }
        catch (PayPalException ex) when (ex.Kind == PayPalFailureKind.Unknown)
        {
            // A void answers 204 No Content; an empty body may not fit the declared type, and a dropped connection leaves the
            // outcome open. Either way the authorization itself says whether it took effect.
            var a = await GetAuthorizationAsync(authorizationId);
            if (a.Status != AuthorizationStatus.Voided.Value) throw;
        }
    }

    public Task<PayPalRefundInfo> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId) =>
        Write("RefundCapturedPayment", async ct =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new PpPayments.RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest
                {
                    Amount = new Money { CurrencyCode = currency, Value = PayPalMoney.Format(amount, currency) },
                    CustomId = customId
                }
            }, SendOnce, ct);
            return new PayPalRefundInfo(r.Id ?? "", r.Status?.Value ?? "", PayPalMoney.Parse(r.Amount) ?? amount, r.CustomId);
        }, (RefundCapturedPaymentError e) => e.TryGetError(out var b) ? Describe(b) : null);

    public Task<PayPalRefundInfo> GetRefundAsync(string refundId, CancellationToken ct = default) =>
        Read("GetRefund", async token =>
        {
            var r = await _client.Payments.GetRefund(new PpPayments.GetRefundRequest { RefundId = refundId }, cancellationToken: token);
            return new PayPalRefundInfo(r.Id ?? refundId, r.Status?.Value ?? "", PayPalMoney.Parse(r.Amount), r.CustomId);
        }, (GetRefundError e) => e.TryGetError(out var b) ? Describe(b) : null, ct);

    // ----------------------------------------------------------------- Vault

    public Task<VaultedCard> CreateVaultTokenAsync(CardDetails card, string merchantCustomerId) =>
        Write("CreatePaymentToken", async ct =>
        {
            var token = await _client.Vault.CreatePaymentToken(new PpVault.CreatePaymentTokenRequest
            {
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Name = card.NameOnCard,
                            Number = card.Number,
                            Expiry = $"{card.ExpiryYear:D4}-{card.ExpiryMonth:D2}",
                            SecurityCode = card.SecurityCode,
                            BillingAddress = ToAddress(card.Billing)
                        }
                    }
                }
            }, SendOnce, ct);
            var c = token.PaymentSource?.Card;
            return new VaultedCard(
                token.Id ?? throw new PayPalException(PayPalFailureKind.Unknown, "PayPal returned a vault token without an id."),
                c?.Brand?.Value, c?.LastDigits, c?.Expiry,
                c?.VerificationStatus is { } vs && vs == CardVerificationStatus.Failed);
        }, (CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var b) ? DescribeVault(b) : null);

    public Task DeleteVaultTokenAsync(string tokenId) =>
        Write("DeletePaymentToken", async ct =>
        {
            await _client.Vault.DeletePaymentToken(new PpVault.DeletePaymentTokenRequest { Id = tokenId }, SendOnce, ct);
            return true;
        }, (DeletePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var b) ? DescribeVault(b) : null);

    // ---------------------------------------------------- Transaction search

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            var r = await _client.TransactionSearch.SearchTransactions(new PpSearch.SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Page = page,
                PageSize = pageSize,
                Fields = "transaction_info",
                BalanceAffectingRecordsOnly = "N"
            }, cancellationToken: cts.Token);

            var rows = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new TransactionRow(
                i!.TransactionId, i.PaypalReferenceId, i.PaypalReferenceIdType?.Value, i.TransactionEventCode, i.TransactionStatus,
                PayPalMoney.Parse(i.TransactionAmount), i.TransactionAmount?.CurrencyCode, PayPalMoney.Parse(i.FeeAmount),
                DateTimeOffset.TryParse(i.TransactionInitiationDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null,
                i.CustomField, i.InvoiceId)).ToList();
            return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? 1, r.TotalItems ?? rows.Count);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate("SearchTransactions", ex.StatusCode, null, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw TranslateTransport("SearchTransactions", ex);
        }
    }

    // ----------------------------------------------------------- Plumbing

    private sealed record Body(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static Body? Describe(Error? e) =>
        e is null ? null : new Body(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).Where(i => i is not null).ToList()!);

    private static Body? DescribeVault(ErrorPaymentMethodTokens? e) =>
        e is null ? null : new Body(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).Where(i => i is not null).ToList()!);

    // A write runs on its own budget only, so a caller hang-up never cuts it once PayPal may have acted.
    private Task<T> Write<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, Body?> read, CancellationToken _ = default)
        where TErr : ApiError => Run(op, call, read, default, writeBudget: true);

    private Task<T> Read<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, Body?> read, CancellationToken ct)
        where TErr : ApiError => Run(op, call, read, ct, writeBudget: false);

    private async Task<T> Run<T, TErr>(string op, Func<CancellationToken, Task<T>> call, Func<TErr, Body?> read, CancellationToken linked, bool writeBudget)
        where TErr : ApiError
    {
        using var cts = writeBudget ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(linked);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (PayPalException) { throw; }
        catch (ApiException<TErr> ex)
        {
            throw Translate(op, ex.StatusCode, read(ex.Error), ex);
        }
        catch (ApiException ex)
        {
            // ResponseDeserializationException lands here: a 2xx we could not read is an unknown outcome, a 4xx/5xx keeps its status.
            throw Translate(op, ex.StatusCode, null, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !linked.IsCancellationRequested)
        {
            throw TranslateTransport(op, ex);
        }
    }

    private PayPalException Translate(string op, System.Net.HttpStatusCode status, Body? body, Exception inner)
    {
        var code = (int)status;
        var kind = code is 401 or 403 ? PayPalFailureKind.Credentials
            : code is >= 400 and < 500 ? PayPalFailureKind.Rejected
            : code >= 500 ? PayPalFailureKind.ProviderFault
            : PayPalFailureKind.Unknown; // a 2xx that could not be read
        _logger.LogWarning("PayPal {Operation} answered HTTP {Status} name={Name} debugId={DebugId} issues={Issues}",
            op, code, body?.Name, body?.DebugId, string.Join(",", body?.Issues ?? []));
        return new PayPalException(kind, $"PayPal refused {op} (HTTP {code}).", code, body?.Name, body?.DebugId, body?.Issues, inner);
    }

    private PayPalException TranslateTransport(string op, Exception ex)
    {
        var kind = ex is AuthSchemeException ? PayPalFailureKind.Credentials : PayPalFailureKind.Unknown;
        _logger.LogWarning("PayPal {Operation} failed without a usable answer: {Type}", op, ex.GetType().Name);
        return new PayPalException(kind, $"No usable answer from PayPal for {op}.", null, null, null, null, ex);
    }

    private static PayPalAuthorization ToAuth(string? id, AuthorizationStatus? status, Money? amount, string? created, string? expires) =>
        new(id ?? "", status?.Value ?? "", PayPalMoney.Parse(amount), ParseTime(created), ParseTime(expires));

    private static PayPalCapture ToCapture(CapturedPayment c) =>
        new(c.Id ?? "", c.Status?.Value ?? "", PayPalMoney.Parse(c.Amount),
            PayPalMoney.Parse(c.SellerReceivableBreakdown?.PaypalFee), PayPalMoney.Parse(c.SellerReceivableBreakdown?.NetAmount), c.CustomId);

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static PayPalServerSdk.Models.Address? ToAddress(BillingAddress? b) =>
        b is null ? null : new PayPalServerSdk.Models.Address
        {
            CountryCode = b.CountryCode,
            AddressLine1 = b.AddressLine1,
            AdminArea2 = b.City,
            AdminArea1 = b.State,
            PostalCode = b.PostalCode
        };
}
