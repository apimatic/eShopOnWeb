using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CardInput(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressInput? Billing)
{
    // Never let card details reach a log through string formatting.
    public override string ToString() => "CardInput { redacted }";
}

public record BillingAddressInput(string CountryCode, string? AddressLine1, string? AddressLine2, string? AdminArea2, string? AdminArea1, string? PostalCode);

public record AuthorizationResult(string PayPalOrderId, string AuthorizationId, string Status, decimal Amount, string Currency, DateTimeOffset? ExpiresAt);
public record AuthorizationInfo(string Id, string Status, decimal? Amount, DateTimeOffset? ExpiresAt);
public record CaptureResult(string CaptureId, string Status, decimal Amount, decimal? Fee, decimal? Net);
public record RefundResult(string RefundId, string Status, decimal Amount);
public record VaultedCard(string TokenId, string? CustomerId, string Brand, string Last4, string? Expiry, string? Name);
public record TransactionRow(string? TransactionId, string? ReferenceId, string? EventCode, string? Status, decimal? Amount, string? Currency, decimal? Fee, string? InvoiceId, string? CustomField, string? InitiatedAt);
public record TransactionPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages, int TotalItems);

/// <summary>
/// The only place that talks to PayPal, and only through PayPalServerSdkClient.
/// Translates every SDK failure into <see cref="PayPalException"/>; no card data is ever logged.
/// </summary>
public class PayPalGateway
{
    private const string Representation = "return=representation";
    private const int WriteAttempts = 3;

    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<PayPalGateway> _log;

    public string Currency { get; }

    public PayPalGateway(PayPalServerSdkClient client, Microsoft.Extensions.Options.IOptions<PayPalSettings> settings, ILogger<PayPalGateway> log)
    {
        _client = client;
        _log = log;
        Currency = settings.Value.Currency!.Trim().ToUpperInvariant();
    }

    public static string Format(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal ParseMoney(string? v) => decimal.Parse(v ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture);
    private static DateTimeOffset? ParseTime(string? v) => DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    private Money Money(decimal amount) => new() { CurrencyCode = Currency, Value = Format(amount) };

    // ------------------------------------------------------------------ authorize

    /// <summary>
    /// Puts a hold (intent AUTHORIZE) for <paramref name="amount"/>. Exactly one of <paramref name="card"/> / <paramref name="vaultId"/>.
    /// <paramref name="requestKey"/> is PayPal's own idempotency key, so replays after a dropped call return the same order.
    /// </summary>
    public async Task<AuthorizationResult> AuthorizeAsync(string requestKey, string invoiceId, string customId, decimal amount,
        CardInput? card, string? vaultId, CancellationToken ct)
    {
        var cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Number = card!.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                Name = card.Name,
                BillingAddress = ToAddress(card.Billing),
            };

        var created = await Write("CreateOrder", () => _client.Orders.CreateOrder(new CreateOrderRequest
        {
            PayPalRequestId = requestKey,
            Prefer = Representation,
            Body = new OrderRequest
            {
                Intent = CheckoutPaymentIntent.Authorize,
                PurchaseUnits =
                [
                    new PurchaseUnitRequest
                    {
                        ReferenceId = customId,
                        InvoiceId = invoiceId,
                        CustomId = customId,
                        Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Format(amount) },
                    },
                ],
                PaymentSource = new PaymentSource { Card = cardRequest },
            },
        }, cancellationToken: ct));

        _log.LogInformation("PayPal order {PayPalOrderId} created for {InvoiceId} with status {Status}", created.Id, invoiceId, created.Status?.Value);
        EnsureNoPayerAction(created.Status);

        var auth = created.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        string? orderId = created.Id;
        if (auth is null)
        {
            var authorized = await Write("AuthorizeOrder", () => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = orderId!,
                PayPalRequestId = "auth-" + requestKey,
                Prefer = Representation,
            }, cancellationToken: ct));
            EnsureNoPayerAction(authorized.Status);
            auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        }

        if (auth?.Id is null)
            throw new PayPalException(422, "The payment was not authorized by PayPal.", issue: "NO_AUTHORIZATION");
        if (auth.Status == AuthorizationStatus.Denied)
            throw new PayPalException(422, "The card was declined.", issue: "AUTHORIZATION_DENIED");

        var authAmount = auth.Amount is null ? amount : ParseMoney(auth.Amount.Value);
        var authCurrency = auth.Amount?.CurrencyCode ?? Currency;
        return new AuthorizationResult(orderId!, auth.Id, auth.Status?.Value ?? "UNKNOWN", authAmount, authCurrency, ParseTime(auth.ExpirationTime));
    }

    private static void EnsureNoPayerAction(OrderStatus? status)
    {
        if (status == OrderStatus.PayerActionRequired)
            throw new PayPalException(409, "PayPal requires the shopper to approve this payment in a browser, which this API does not support.", issue: "PAYER_ACTION_REQUIRED");
    }

    private static PayPalServerSdk.Models.Address? ToAddress(BillingAddressInput? b) => b is null ? null : new PayPalServerSdk.Models.Address
    {
        CountryCode = b.CountryCode,
        AddressLine1 = b.AddressLine1,
        AddressLine2 = b.AddressLine2,
        AdminArea1 = b.AdminArea1,
        AdminArea2 = b.AdminArea2,
        PostalCode = b.PostalCode,
    };

    // ------------------------------------------------------------------ authorization lifecycle

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Read("GetAuthorizedPayment", () => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct));
        return ToInfo(a);
    }

    private static AuthorizationInfo ToInfo(PaymentAuthorization a) =>
        new(a.Id ?? "", a.Status?.Value ?? "UNKNOWN", a.Amount is null ? null : ParseMoney(a.Amount.Value), ParseTime(a.ExpirationTime));

    public async Task<CaptureResult> CaptureAsync(string requestKey, string authorizationId, decimal amount, CancellationToken ct)
    {
        var c = await Write("CaptureAuthorizedPayment", () => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestKey,
            Prefer = Representation,
            Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true },
        }, cancellationToken: ct));
        if (c.Id is null) throw new PayPalException(502, "PayPal returned a capture without an id.", outcomeUnknown: true);

        var breakdown = c.SellerReceivableBreakdown;
        if (breakdown is null)
        {
            // Minimal replies may omit the breakdown; ask PayPal for its own record.
            var full = await Read("GetCapturedPayment", () => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = c.Id }, cancellationToken: ct));
            c = full;
            breakdown = full.SellerReceivableBreakdown;
        }
        return new CaptureResult(c.Id, c.Status?.Value ?? "UNKNOWN",
            c.Amount is null ? amount : ParseMoney(c.Amount.Value),
            breakdown?.PaypalFee is null ? null : ParseMoney(breakdown.PaypalFee.Value),
            breakdown?.NetAmount is null ? null : ParseMoney(breakdown.NetAmount.Value));
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string requestKey, string authorizationId, CancellationToken ct)
    {
        var a = await Write("ReauthorizePayment", () => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestKey,
            Prefer = Representation,
        }, cancellationToken: ct));
        return ToInfo(a);
    }

    public async Task<AuthorizationInfo> VoidAsync(string requestKey, string authorizationId, CancellationToken ct)
    {
        // VoidPayment replies 204 with no body under return=minimal; read the resulting record instead of trusting the reply shape.
        try
        {
            await Write("VoidPayment", async () => await _client.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestKey,
                Prefer = Representation,
            }, cancellationToken: ct));
        }
        catch (PayPalException ex) when (ex.OutcomeUnknown && ex.HttpStatus == 502)
        {
            // An empty/odd 2xx body: PayPal's own record below settles whether the hold was released.
            _log.LogWarning("VoidPayment reply unreadable; reading the authorization to settle the outcome");
        }
        return await GetAuthorizationAsync(authorizationId, ct);
    }

    public async Task<RefundResult> RefundAsync(string requestKey, string captureId, decimal? amount, string customId, CancellationToken ct)
    {
        var r = await Write("RefundCapturedPayment", () => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestKey,
            Prefer = Representation,
            Body = new RefundRequest { Amount = amount is null ? null : Money(amount.Value), CustomId = customId },
        }, cancellationToken: ct));
        if (r.Id is null) throw new PayPalException(502, "PayPal returned a refund without an id.", outcomeUnknown: true);
        return new RefundResult(r.Id, r.Status?.Value ?? "UNKNOWN", r.Amount is null ? (amount ?? 0m) : ParseMoney(r.Amount.Value));
    }

    // ------------------------------------------------------------------ vault

    public async Task<VaultedCard> SaveCardAsync(string requestKey, CardInput card, string merchantCustomerId, string? payPalCustomerId, CancellationToken ct)
    {
        var t = await Write("CreatePaymentToken", () => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestKey,
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        Name = card.Name,
                        BillingAddress = ToAddress(card.Billing),
                    },
                },
                Customer = payPalCustomerId is not null
                    ? new PayPalServerSdk.Models.Customer { Id = payPalCustomerId }
                    : new PayPalServerSdk.Models.Customer { MerchantCustomerId = merchantCustomerId },
            },
        }, cancellationToken: ct));

        if (t.Id is null) throw new PayPalException(502, "PayPal returned a saved card without an id.", outcomeUnknown: true);
        var c = t.PaymentSource?.Card;
        return new VaultedCard(t.Id, t.Customer?.Id,
            c?.Brand?.Value ?? "UNKNOWN",
            c?.LastDigits ?? LastFour(card.Number),
            c?.Expiry ?? card.Expiry,
            c?.Name ?? card.Name);
    }

    private static string LastFour(string pan) { var d = new string(pan.Where(char.IsDigit).ToArray()); return d.Length >= 4 ? d[^4..] : d; }

    public async Task DeleteCardAsync(string tokenId, CancellationToken ct)
    {
        await Write("DeletePaymentToken", async () => await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct), replay: false);
    }

    // ------------------------------------------------------------------ reporting

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct)
    {
        const string fmt = "yyyy-MM-ddTHH:mm:ssZ";
        var r = await Read("SearchTransactions", () => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = from.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
            EndDate = to.UtcDateTime.ToString(fmt, CultureInfo.InvariantCulture),
            PageSize = 500,
            Page = page,
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N",
        }, cancellationToken: ct));

        var rows = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new TransactionRow(
            i!.TransactionId, i.PaypalReferenceId, i.TransactionEventCode, i.TransactionStatus,
            i.TransactionAmount is null ? null : ParseMoney(i.TransactionAmount.Value), i.TransactionAmount?.CurrencyCode,
            i.FeeAmount is null ? null : ParseMoney(i.FeeAmount.Value), i.InvoiceId, i.CustomField, i.TransactionInitiationDate)).ToList();
        return new TransactionPage(rows, r.Page ?? page, r.TotalPages ?? 1, r.TotalItems ?? rows.Count);
    }

    // ------------------------------------------------------------------ error boundary

    /// <summary>A read: the SDK may resend it; a failure is never an "unknown outcome".</summary>
    private Task<T> Read<T>(string op, Func<Task<T>> call) => Execute(op, call, replay: false);

    /// <summary>A write carrying PayPal-Request-Id: a dropped/timed-out call is replayed with the same key, so PayPal answers with the record it already holds.</summary>
    private Task<T> Write<T>(string op, Func<Task<T>> call, bool replay = true) => Execute(op, call, replay);

    private Task Write(string op, Func<Task> call, bool replay = true) =>
        Execute<int>(op, async () => { await call(); return 0; }, replay);

    private async Task<T> Execute<T>(string op, Func<Task<T>> call, bool replay)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (SdkTimeoutException ex)
            {
                if (replay && attempt < WriteAttempts) { _log.LogWarning("PayPal {Op} timed out (attempt {Attempt}); replaying with the same request id", op, attempt); continue; }
                throw new PayPalException(504, $"PayPal did not answer {op} in time; the outcome is unknown, repeat the request to settle it.", outcomeUnknown: true, inner: ex);
            }
            catch (SdkConnectionException ex)
            {
                if (replay && attempt < WriteAttempts) { _log.LogWarning("PayPal {Op} connection failed (attempt {Attempt}); replaying with the same request id", op, attempt); continue; }
                throw new PayPalException(502, $"PayPal could not be reached for {op}; the outcome is unknown, repeat the request to settle it.", outcomeUnknown: true, inner: ex);
            }
            catch (ResponseDeserializationException ex)
            {
                var ok = (int)ex.StatusCode is >= 200 and < 300;
                _log.LogError(ex, "PayPal {Op} returned an unreadable body (HTTP {Status})", op, (int)ex.StatusCode);
                throw new PayPalException(ok ? 502 : MapStatus((int)ex.StatusCode), $"PayPal returned a response for {op} that could not be processed.", outcomeUnknown: ok, inner: ex);
            }
            catch (ApiException ex)
            {
                throw Translate(op, ex);
            }
            catch (AuthSchemeException ex)
            {
                _log.LogError(ex, "PayPal credentials missing or rejected while calling {Op}", op);
                throw new PayPalException(502, "The payment provider is unavailable (an access token could not be obtained).", inner: ex);
            }
        }
    }

    private PayPalException Translate(string op, ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var e = ExtractError(ex);
        var issue = e.Issues.Count == 0 ? e.Name : string.Join(",", e.Issues);
        _log.LogWarning("PayPal {Op} failed: HTTP {Status} name={Name} issue={Issue} debug_id={DebugId}", op, status, e.Name, issue, e.DebugId);
        var message = status is 401 or 403
            ? "The payment provider rejected this server's credentials."
            : $"PayPal rejected {op}: {e.Message ?? e.Name ?? "HTTP " + status}{(issue is { Length: > 0 } ? " [" + issue + "]" : "")}";
        return new PayPalException(MapStatus(status), message, e.DebugId, issue, inner: ex);
    }

    private static int MapStatus(int s) => s switch
    {
        401 or 403 => 502,
        429 => 503,
        400 or 422 => 422,
        409 => 409,
        >= 400 and < 500 => 502,   // e.g. 404 on an id we stored: an inconsistency at the provider, not the caller's mistake
        _ => 502,
    };

    private record ErrInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static ErrInfo From(PayPalServerSdk.Models.Error e) => new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToList());
    private static ErrInfo From(ErrorPaymentMethodTokens e) => new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToList());
    private static readonly ErrInfo None = new(null, null, null, []);

    // Typed bodies are only reachable on the concrete {Operation}Error, so the per-operation types are listed here, once.
    private static ErrInfo ExtractError(ApiException ex) => ex switch
    {
        ApiException<CreateOrderError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<AuthorizeOrderError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<GetAuthorizedPaymentError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<CaptureAuthorizedPaymentError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<GetCapturedPaymentError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<ReauthorizePaymentError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<VoidPaymentError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<RefundCapturedPaymentError> x => x.Error.TryGetError(out var b) ? From(b) : None,
        ApiException<CreatePaymentTokenError> x => x.Error.TryGetErrorPaymentMethodTokens(out var b) ? From(b) : None,
        ApiException<DeletePaymentTokenError> x => x.Error.TryGetErrorPaymentMethodTokens(out var b) ? From(b) : None,
        ApiException<RawError> x => new ErrInfo(null, TruncateBody(x.Error), null, []),
        _ => None,
    };

    private static string? TruncateBody(RawError raw)
    {
        try { var s = raw.ReadAsString(); return s.Length > 300 ? s[..300] : s; } catch { return null; }
    }
}
