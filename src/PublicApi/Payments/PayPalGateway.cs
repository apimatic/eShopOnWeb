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
using PayPalServerSdk.Models.Enums;
using Sdk = PayPalServerSdk.Models;
using ReqO = PayPalServerSdk.Requests.Orders;
using ReqP = PayPalServerSdk.Requests.Payments;
using ReqT = PayPalServerSdk.Requests.TransactionSearch;
using ReqV = PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CardInput(string Number, string Expiry, string SecurityCode, string? Name);
public record AuthorizationInfo(string? PayPalOrderId, string AuthorizationId, string? Status, decimal? Amount, DateTimeOffset? ExpiresAt, DateTimeOffset? CreatedAt);
public record CaptureInfo(string CaptureId, string? Status, decimal? Gross, decimal? Fee, decimal? Net);
public record RefundInfo(string? RefundId, string? Status, decimal? Amount);
public record VaultedCard(string TokenId, string? Brand, string? Last4, string? Expiry);
public record SearchPage(IReadOnlyList<Sdk.TransactionDetails> Items, int TotalPages);

/// <summary>
/// The only class that talks to PayPal, through the paypal-server-sdk client. Every write is sent once
/// (retries off); PayPal-Request-Id keys make a deliberate repeat harmless at PayPal.
/// </summary>
public class PayPalGateway
{
    // One shared retries-off RequestOptions for every write: the SDK never resends a write on its own.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private const string Representation = "return=representation";
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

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

    private Sdk.Money Money(decimal amount) => new() { CurrencyCode = Currency, Value = Amounts.Format(amount, Currency) };

    // ---------------------------------------------------------------- authorize

    public async Task<AuthorizationInfo> AuthorizeAsync(int eshopOrderId, string salt, int attempt, decimal amount, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var cardRequest = vaultId is not null
            ? new Sdk.CardRequest { VaultId = vaultId }
            : new Sdk.CardRequest { Name = card!.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode };

        var order = await Write("CreateOrder", ct, async t => await _client.Orders.CreateOrder(new ReqO.CreateOrderRequest
        {
            PayPalRequestId = $"auth-{salt}-{attempt}",
            Prefer = Representation,
            Body = new Sdk.OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new Sdk.PurchaseUnitRequest
                    {
                        ReferenceId = $"order-{eshopOrderId}",
                        CustomId = eshopOrderId.ToString(),
                        Amount = new Sdk.AmountWithBreakdown { CurrencyCode = Currency, Value = Amounts.Format(amount, Currency) },
                    },
                ],
                PaymentSource = new Sdk.PaymentSource { Card = cardRequest },
            },
        }, SendOnce, t), e => (e as ApiException<CreateOrderError>)?.Error.TryGetError(out var x) == true ? x : null);

        if (order.Status == OrderStatus.PayerActionRequired)
            throw ApproveRequired();

        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        if (auth?.Id is null && (order.Status == OrderStatus.Created || order.Status == OrderStatus.Approved) && order.Id is not null)
        {
            var authorized = await Write("AuthorizeOrder", ct, async t => await _client.Orders.AuthorizeOrder(new ReqO.AuthorizeOrderRequest
            {
                Id = order.Id,
                PayPalRequestId = $"authz-{salt}-{attempt}",
                Prefer = Representation,
            }, SendOnce, t), e => (e as ApiException<AuthorizeOrderError>)?.Error.TryGetError(out var x) == true ? x : null);
            if (authorized.Status == OrderStatus.PayerActionRequired)
                throw ApproveRequired();
            auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        }

        if (auth?.Id is null)
            throw new PaymentException(502, "PayPal did not return an authorization for this payment.", "NO_AUTHORIZATION", definitive: true);
        if (auth.Status == AuthorizationStatus.Denied)
            throw new PaymentException(422, "The card was declined by PayPal.", "AUTHORIZATION_DENIED", definitive: true);

        return new AuthorizationInfo(order.Id, auth.Id, auth.Status?.Value, Amounts.Parse(auth.Amount?.Value), Parse(auth.ExpirationTime), Parse(auth.CreateTime));
    }

    private static PaymentException ApproveRequired() => new(409,
        "PayPal requires the shopper to approve this payment in a browser (3-D Secure / payer action). This API only supports direct card payments that need no approval.",
        "PAYER_ACTION_REQUIRED", definitive: true);

    // ---------------------------------------------------------------- vault

    public async Task<VaultedCard> SaveCardAsync(string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        var token = await Write("CreatePaymentToken", ct, async t => await _client.Vault.CreatePaymentToken(new ReqV.CreatePaymentTokenRequest
        {
            PayPalRequestId = "pm-" + Guid.NewGuid().ToString("N"),
            Body = new Sdk.PaymentTokenRequest
            {
                Customer = new Sdk.Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new Sdk.PaymentTokenRequestPaymentSource
                {
                    Card = new Sdk.PaymentTokenRequestCard { Name = card.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode },
                },
            },
        }, SendOnce, t), e => null, vaultError: e => (e as ApiException<CreatePaymentTokenError>)?.Error.TryGetErrorPaymentMethodTokens(out var x) == true ? x : null);

        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "PayPal did not return a vault token for this card.", "NO_TOKEN", definitive: true);
        var c = token.PaymentSource?.Card;
        if (c?.VerificationStatus is { } vs && vs == CardVerificationStatus.Failed)
            throw new PaymentException(422, "PayPal could not verify this card.", "CARD_VERIFICATION_FAILED", definitive: true);
        return new VaultedCard(token.Id, c?.Brand?.Value, c?.LastDigits, c?.Expiry);
    }

    public async Task DeleteCardAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Write<object?>("DeletePaymentToken", ct, async t => { await _client.Vault.DeletePaymentToken(new ReqV.DeletePaymentTokenRequest { Id = tokenId }, SendOnce, t); return null; },
                e => null);
        }
        catch (PaymentException ex) when (ex.HttpStatus == 404) { /* already gone at PayPal */ }
    }

    // ---------------------------------------------------------------- payments

    public Task<Sdk.PaymentAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct) =>
        Read("GetAuthorizedPayment", ct, t => _client.Payments.GetAuthorizedPayment(new ReqP.GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, null, t),
            e => (e as ApiException<GetAuthorizedPaymentError>)?.Error.TryGetError(out var x) == true ? x : null);

    public async Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        var r = await Write("ReauthorizePayment", ct, async t => await _client.Payments.ReauthorizePayment(new ReqP.ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new Sdk.ReauthorizeRequest { Amount = Money(amount) },
        }, SendOnce, t), e => (e as ApiException<ReauthorizePaymentError>)?.Error.TryGetError(out var x) == true ? x : null);
        return new AuthorizationInfo(null, r.Id ?? authorizationId, r.Status?.Value, Amounts.Parse(r.Amount?.Value), Parse(r.ExpirationTime), Parse(r.CreateTime));
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        var c = await Write("CaptureAuthorizedPayment", ct, async t => await _client.Payments.CaptureAuthorizedPayment(new ReqP.CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new Sdk.CaptureRequest { Amount = Money(amount), FinalCapture = true },
        }, SendOnce, t), e => (e as ApiException<CaptureAuthorizedPaymentError>)?.Error.TryGetError(out var x) == true ? x : null);

        if (c.Id is null)
            throw new PaymentException(502, "PayPal did not return a capture id.", "NO_CAPTURE", outcomeUnknown: true);
        if (c.SellerReceivableBreakdown is null)
        {
            // Fee/net only come with the representation; ask once more if they were left out. Never compute a fee ourselves.
            var again = await Read("GetCapturedPayment", ct, t => _client.Payments.GetCapturedPayment(new ReqP.GetCapturedPaymentRequest { CaptureId = c.Id }, null, t),
                e => (e as ApiException<GetCapturedPaymentError>)?.Error.TryGetError(out var x) == true ? x : null);
            c = again;
        }
        var b = c.SellerReceivableBreakdown;
        return new CaptureInfo(c.Id!, c.Status?.Value, Amounts.Parse(b?.GrossAmount.Value) ?? Amounts.Parse(c.Amount?.Value), Amounts.Parse(b?.PaypalFee?.Value), Amounts.Parse(b?.NetAmount?.Value));
    }

    public async Task<string?> VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var v = await Write("VoidPayment", ct, async t => await _client.Payments.VoidPayment(new ReqP.VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
        }, SendOnce, t), e => (e as ApiException<VoidPaymentError>)?.Error.TryGetError(out var x) == true ? x : null);
        return v?.Status?.Value;
    }

    public async Task<RefundInfo> RefundAsync(string captureId, decimal amount, string requestId, CancellationToken ct)
    {
        var r = await Write("RefundCapturedPayment", ct, async t => await _client.Payments.RefundCapturedPayment(new ReqP.RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = Representation,
            Body = new Sdk.RefundRequest { Amount = Money(amount) },
        }, SendOnce, t), e => (e as ApiException<RefundCapturedPaymentError>)?.Error.TryGetError(out var x) == true ? x : null);
        return new RefundInfo(r.Id, r.Status?.Value, Amounts.Parse(r.Amount?.Value));
    }

    // ---------------------------------------------------------------- transaction search (reads keep client retries)

    public async Task<SearchPage> SearchAsync(string start, string end, int page, CancellationToken ct)
    {
        try
        {
            var r = await _client.TransactionSearch.SearchTransactions(new ReqT.SearchTransactionsRequest
            {
                StartDate = start,
                EndDate = end,
                Page = page,
                PageSize = 500,
                BalanceAffectingRecordsOnly = "N",
            }, null, ct);
            return new SearchPage(r.TransactionDetails ?? [], r.TotalPages ?? 1);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("PayPal SearchTransactions answered HTTP {Status}", (int)ex.StatusCode);
            throw new PaymentException(ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity ? 422 : 502,
                $"PayPal transaction search refused the request (HTTP {(int)ex.StatusCode}).", "SEARCH_FAILED", definitive: true, inner: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new PaymentException(502, "PayPal returned a transaction search response that could not be processed.", "SEARCH_UNREADABLE", inner: ex);
        }
        catch (SdkException ex) when (ex is not ApiException)
        {
            _logger.LogError(ex, "PayPal SearchTransactions failed to complete");
            throw new PaymentException(502, "PayPal could not be reached for the transaction search.", "PAYPAL_UNREACHABLE", inner: ex);
        }
    }

    // ---------------------------------------------------------------- plumbing

    private Task<T> Read<T>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> call, Func<ApiException, Sdk.Error?> typed) =>
        Invoke(op, ct, call, typed, null, isWrite: false);

    private async Task<T> Write<T>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> call, Func<ApiException, Sdk.Error?> typed,
        Func<ApiException, Sdk.ErrorPaymentMethodTokens?>? vaultError = null)
    {
        // A write runs on its own budget, not on the caller's abort token: a hang-up must not cut it after PayPal may have acted.
        using var cts = new CancellationTokenSource(WriteBudget);
        return await Invoke(op, cts.Token, call, typed, vaultError, isWrite: true);
    }

    private async Task<T> Invoke<T>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> call, Func<ApiException, Sdk.Error?> typed,
        Func<ApiException, Sdk.ErrorPaymentMethodTokens?>? vaultError, bool isWrite)
    {
        try
        {
            return await call(ct);
        }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError("PayPal {Operation} returned an unreadable body (HTTP {Status})", op, (int)ex.StatusCode);
            throw new PaymentException(ok ? 502 : MapStatus((int)ex.StatusCode), "PayPal returned a response that could not be processed.", "PAYPAL_UNREADABLE",
                outcomeUnknown: isWrite && ok, definitive: !ok, inner: ex);
        }
        catch (ApiException ex)
        {
            string? name = null, issues = null, debugId = null;
            var e = typed(ex);
            if (e is not null)
            {
                name = e.Name;
                debugId = e.DebugId;
                issues = e.Details is { Count: > 0 } d ? string.Join(", ", d.Select(x => x.Issue).Where(i => i is not null)) : null;
            }
            else if (vaultError?.Invoke(ex) is { } v)
            {
                name = v.Name;
                debugId = v.DebugId;
                issues = v.Details is { Count: > 0 } d ? string.Join(", ", d.Select(x => x.Issue).Where(i => i is not null)) : null;
            }
            var status = (int)ex.StatusCode;
            _logger.LogWarning("PayPal {Operation} refused: HTTP {Status} {Name} [{Issues}] debug_id={DebugId}", op, status, name, issues, debugId);
            var detail = string.IsNullOrEmpty(issues) ? name : issues;
            throw new PaymentException(MapStatus(status), $"PayPal refused {op} (HTTP {status}{(detail is null ? "" : ": " + detail)}).", issues ?? name ?? "PAYPAL_REFUSED", definitive: true, inner: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("PayPal {Operation} timed out", op);
            throw new PaymentException(504, $"PayPal did not answer {op} in time.{(isWrite ? " The outcome is unknown." : "")}", "PAYPAL_TIMEOUT", outcomeUnknown: isWrite, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("PayPal {Operation} connection failed", op);
            throw new PaymentException(502, $"PayPal could not be reached for {op}.{(isWrite ? " The outcome is unknown." : "")}", "PAYPAL_UNREACHABLE", outcomeUnknown: isWrite, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "PayPal credentials were not accepted");
            throw new PaymentException(502, "The payment provider rejected this application's credentials.", "PAYPAL_AUTH", definitive: true, inner: ex);
        }
        catch (OperationCanceledException) when (isWrite && ct.IsCancellationRequested)
        {
            throw new PaymentException(504, $"{op} did not finish within its time budget. The outcome is unknown.", "PAYPAL_TIMEOUT", outcomeUnknown: true);
        }
    }

    // PayPal 4xx that the caller can act on surface as 4xx; credentials/quota/unknown surface as 5xx.
    private static int MapStatus(int paypalStatus) => paypalStatus switch
    {
        400 or 422 => 422,
        409 => 409,
        429 => 503,
        _ => 502,
    };

    private static DateTimeOffset? Parse(string? s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
