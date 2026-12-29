using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Core.Models;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public sealed record CardInput(string? Name, string Number, string Expiry, string? SecurityCode, BillingAddressInput? BillingAddress);
public sealed record BillingAddressInput(string? AddressLine1, string? City, string? State, string? PostalCode, string CountryCode);

public sealed record AuthorizationInfo(string Id, string Status, decimal? Amount, DateTimeOffset? Created, DateTimeOffset? Updated, DateTimeOffset? Expires);
public sealed record AuthorizeOutcome(string PayPalOrderId, AuthorizationInfo? Authorization, bool ChallengeRequired, string? Brand, string? LastDigits);
public sealed record CaptureInfo(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);
public sealed record RefundInfo(string Id, string Status, decimal? Amount);
public sealed record VaultedCard(string Id, string? CustomerId, string? Brand, string? LastDigits, string? Expiry, bool VerificationFailed);
public sealed record TransactionRecord(string? TransactionId, string? ReferenceId, string? ReferenceType, string? InvoiceId, string? EventCode,
    string? Status, string? Amount, string? Currency, string? Date);
public sealed record TransactionPage(IReadOnlyList<TransactionRecord> Transactions, int? TotalPages, string? LastRefreshed);

/// <summary>
/// The only place the PayPal Server SDK is called. Translates every SDK failure into <see cref="PaymentException"/>.
/// Writes pass one retries-off RequestOptions (sent once); reads keep the client's retries.
/// </summary>
public sealed class PayPalGateway
{
    // Every write is sent exactly once by the SDK; a repeat is settled by a read, never a blind resend.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalOptions _options;
    private readonly ILogger<PayPalGateway> _log;

    public PayPalGateway(PayPalServerSdkClient client, PayPalOptions options, ILogger<PayPalGateway> log)
    {
        _client = client;
        _options = options;
        _log = log;
    }

    public string Currency => _options.CurrencyCode;

    /// <summary>The total budget of one handler. A write runs on the budget alone so a client hang-up never cuts it.</summary>
    public CancellationTokenSource Budget(CancellationToken requestAborted, bool write, TimeSpan? span = null)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(span ?? CallBudget);
        return cts;
    }

    public static string Hash(string prefix, string value)
        => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();

    public string Format(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? Parse(string? v) => decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? ParseDate(string? v) => DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    private Money Money(decimal amount) => new() { CurrencyCode = Currency, Value = Format(amount) };

    // ---------------------------------------------------------------- orders / authorizations

    public async Task<string> CreateOrderAsync(decimal amount, string invoiceId, string customId, string requestId, CancellationToken ct)
    {
        var request = new CreateOrderRequest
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
                        Amount = new AmountWithBreakdown { CurrencyCode = Currency, Value = Format(amount) },
                        InvoiceId = invoiceId,
                        CustomId = customId,
                    },
                ],
            },
        };
        var order = await Send("create_order", true,
            () => _client.Orders.CreateOrderAsResult(request, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);
        return order.Id ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return an order id.", outcomeUnknown: true);
    }

    public async Task<AuthorizeOutcome> AuthorizeAsync(string payPalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        var cardRequest = vaultId is not null
            ? new CardRequest { VaultId = vaultId }
            : new CardRequest
            {
                Name = card!.Name,
                Number = card.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                BillingAddress = card.BillingAddress is null ? null : new Address
                {
                    AddressLine1 = card.BillingAddress.AddressLine1,
                    AdminArea2 = card.BillingAddress.City,
                    AdminArea1 = card.BillingAddress.State,
                    PostalCode = card.BillingAddress.PostalCode,
                    CountryCode = card.BillingAddress.CountryCode,
                },
            };
        var request = new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } },
        };
        var r = await Send("authorize_order", true,
            () => _client.Orders.AuthorizeOrderAsResult(request, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);

        var cardResp = r.PaymentSource?.Card;
        var challenge = r.Status == OrderStatus.PayerActionRequired
            || (r.Links?.Any(l => l.Rel != null && (l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase)
                                                    || l.Rel.Contains("approve", StringComparison.OrdinalIgnoreCase))) ?? false);
        var auth = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        AuthorizationInfo? info = auth?.Id is null ? null : new AuthorizationInfo(auth.Id, auth.Status?.Value ?? "UNKNOWN",
            Parse(auth.Amount?.Value), ParseDate(auth.CreateTime), ParseDate(auth.UpdateTime), ParseDate(auth.ExpirationTime));
        return new AuthorizeOutcome(payPalOrderId, info, challenge, cardResp?.Brand?.Value, cardResp?.LastDigits);
    }

    /// <summary>Reads PayPal's own order to find the authorization (used to settle a dropped authorize).</summary>
    public async Task<AuthorizationInfo?> FindOrderAuthorizationAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Send("get_order", false,
            () => _client.Orders.GetOrderAsResult(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);
        var auth = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        return auth?.Id is null ? null : new AuthorizationInfo(auth.Id, auth.Status?.Value ?? "UNKNOWN",
            Parse(auth.Amount?.Value), ParseDate(auth.CreateTime), ParseDate(auth.UpdateTime), ParseDate(auth.ExpirationTime));
    }

    /// <summary>Reads PayPal's own order to find the capture (used to settle a dropped capture).</summary>
    public async Task<CaptureInfo?> FindOrderCaptureAsync(string payPalOrderId, CancellationToken ct)
    {
        var order = await Send("get_order", false,
            () => _client.Orders.GetOrderAsResult(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);
        var cap = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        return cap?.Id is null ? null : await GetCaptureAsync(cap.Id, ct);
    }

    public async Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        var a = await Send("get_authorization", false,
            () => _client.Payments.GetAuthorizedPaymentAsResult(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);
        return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", Parse(a.Amount?.Value),
            ParseDate(a.CreateTime), ParseDate(a.UpdateTime), ParseDate(a.ExpirationTime));
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct)
    {
        var request = new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = Money(amount) },
        };
        var a = await Send("reauthorize", true,
            () => _client.Payments.ReauthorizePaymentAsResult(request, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);
        return new AuthorizationInfo(a.Id ?? authorizationId, a.Status?.Value ?? "UNKNOWN", Parse(a.Amount?.Value),
            ParseDate(a.CreateTime), ParseDate(a.UpdateTime), ParseDate(a.ExpirationTime));
    }

    public async Task VoidAsync(string authorizationId, string requestId, CancellationToken ct)
    {
        var request = new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId };
        await Send("void_authorization", true,
            () => _client.Payments.VoidPaymentAsResult(request, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);
    }

    public async Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string invoiceId, string requestId, CancellationToken ct)
    {
        var request = new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest { Amount = Money(amount), FinalCapture = true, InvoiceId = invoiceId },
        };
        var c = await Send("capture", true,
            () => _client.Payments.CaptureAuthorizedPaymentAsResult(request, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);
        if (c.Id is null)
            throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a capture id.", outcomeUnknown: true);
        if (c.SellerReceivableBreakdown?.PaypalFee is null || c.SellerReceivableBreakdown.NetAmount is null)
            return await GetCaptureAsync(c.Id, ct);   // the minimal response omitted the breakdown: PayPal's full record
        return ToCapture(c);
    }

    public async Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        var c = await Send("get_capture", false,
            () => _client.Payments.GetCapturedPaymentAsResult(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);
        return ToCapture(c);
    }

    private static CaptureInfo ToCapture(CapturedPayment c) => new(c.Id!, c.Status?.Value ?? "UNKNOWN", Parse(c.Amount?.Value),
        Parse(c.SellerReceivableBreakdown?.PaypalFee?.Value), Parse(c.SellerReceivableBreakdown?.NetAmount?.Value));

    public async Task<RefundInfo> RefundAsync(string captureId, decimal amount, string requestId, string? note, CancellationToken ct)
    {
        var request = new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest { Amount = Money(amount), NoteToPayer = note },
        };
        var r = await Send("refund", true,
            () => _client.Payments.RefundCapturedPaymentAsResult(request, SendOnce, ct), e => e.TryGetError(out var b) ? Describe(b) : null);
        if (r.Id is null)
            throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a refund id.", outcomeUnknown: true);
        return new RefundInfo(r.Id, r.Status?.Value ?? "UNKNOWN", Parse(r.Amount?.Value));
    }

    public async Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct)
    {
        var r = await Send("get_refund", false,
            () => _client.Payments.GetRefundAsResult(new GetRefundRequest { RefundId = refundId }, cancellationToken: ct),
            e => e.TryGetError(out var b) ? Describe(b) : null);
        return new RefundInfo(r.Id ?? refundId, r.Status?.Value ?? "UNKNOWN", Parse(r.Amount?.Value));
    }

    // ---------------------------------------------------------------- vault

    public async Task<VaultedCard> SaveCardAsync(CardInput card, string? payPalCustomerId, string merchantCustomerId, CancellationToken ct)
    {
        var request = new CreatePaymentTokenRequest
        {
            // saving another card is a new act: a fresh key per save
            PayPalRequestId = Guid.NewGuid().ToString("N"),
            Body = new PaymentTokenRequest
            {
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Name = card.Name,
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        BillingAddress = card.BillingAddress is null ? null : new Address
                        {
                            AddressLine1 = card.BillingAddress.AddressLine1,
                            AdminArea2 = card.BillingAddress.City,
                            AdminArea1 = card.BillingAddress.State,
                            PostalCode = card.BillingAddress.PostalCode,
                            CountryCode = card.BillingAddress.CountryCode,
                        },
                    },
                },
                Customer = payPalCustomerId is not null
                    ? new Customer { Id = payPalCustomerId }
                    : new Customer { MerchantCustomerId = merchantCustomerId },
            },
        };
        var t = await Send("save_card", true,
            () => _client.Vault.CreatePaymentTokenAsResult(request, SendOnce, ct), e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);
        return ToVaulted(t) ?? throw new PaymentException(502, "paypal_bad_response", "PayPal did not return a payment token.", outcomeUnknown: true);
    }

    private static VaultedCard? ToVaulted(PaymentTokenResponse t)
    {
        if (t.Id is null) return null;
        var c = t.PaymentSource?.Card;
        return new VaultedCard(t.Id, t.Customer?.Id, c?.Brand?.Value, c?.LastDigits, c?.Expiry,
            c?.VerificationStatus is { } v && v.Is("FAILED"));
    }

    /// <summary>Lists (at most 50) cards of a PayPal customer: the vault cannot page beyond that.</summary>
    public async Task<IReadOnlyList<VaultedCard>> ListCardsAsync(string payPalCustomerId, CancellationToken ct)
    {
        var all = new List<VaultedCard>();
        for (var page = 1; page <= 10; page++)
        {
            var resp = await Send("list_cards", false,
                () => _client.Vault.ListCustomerPaymentTokensAsResult(
                    new ListCustomerPaymentTokensRequest { CustomerId = payPalCustomerId, Page = page, PageSize = 5, TotalRequired = true }, cancellationToken: ct),
                e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);
            all.AddRange((resp.PaymentTokens ?? []).Select(ToVaulted).Where(v => v is not null)!);
            if (page >= (resp.TotalPages ?? 1) || (resp.PaymentTokens?.Count ?? 0) < 5) break;
        }
        return all;
    }

    /// <summary>True when the token still exists at PayPal.</summary>
    public async Task<bool> CardExistsAsync(string paymentTokenId, CancellationToken ct)
    {
        try
        {
            await Send("get_card", false,
                () => _client.Vault.GetPaymentTokenAsResult(new GetPaymentTokenRequest { Id = paymentTokenId }, cancellationToken: ct),
                e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);
            return true;
        }
        catch (PaymentException ex) when (ex.StatusCode == 404 || ex.Code is "INVALID_RESOURCE_ID" or "RESOURCE_NOT_FOUND")
        {
            return false;
        }
    }

    public async Task DeleteCardAsync(string paymentTokenId, CancellationToken ct)
    {
        await Send("delete_card", true,
            () => _client.Vault.DeletePaymentTokenAsResult(new DeletePaymentTokenRequest { Id = paymentTokenId }, SendOnce, ct),
            e => e.TryGetErrorPaymentMethodTokens(out var b) ? Describe(b) : null);
    }

    // ---------------------------------------------------------------- reporting

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct)
    {
        var request = new SearchTransactionsRequest
        {
            StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            BalanceAffectingRecordsOnly = "N",
            PageSize = 500,
            Page = page,
        };
        var r = await Send("search_transactions", false,
            () => _client.TransactionSearch.SearchTransactionsAsResult(request, cancellationToken: ct), _ => null);
        var list = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new TransactionRecord(
            i!.TransactionId, i.PaypalReferenceId, i.PaypalReferenceIdType?.Value, i.InvoiceId, i.TransactionEventCode,
            i.TransactionStatus, i.TransactionAmount?.Value, i.TransactionAmount?.CurrencyCode, i.TransactionInitiationDate)).ToList();
        return new TransactionPage(list, r.TotalPages, r.LastRefreshedDatetime);
    }

    // ---------------------------------------------------------------- error boundary

    private sealed record Problem(string? Name, string? Message, string? DebugId, string? Issues);

    private static Problem Describe(Error e) => new(e.Name, e.Message, e.DebugId,
        e.Details is null ? null : string.Join(",", e.Details.Select(d => d.Issue)));

    private static Problem Describe(ErrorPaymentMethodTokens e) => new(e.Name, e.Message, e.DebugId,
        e.Details is null ? null : string.Join(",", e.Details.Select(d => d.Issue)));

    /// <summary>
    /// The one catch ladder. Provider answers become a caller-meaningful status; transport/unreadable answers on a write
    /// are flagged outcome-unknown so the caller code can settle them with a read.
    /// </summary>
    private async Task<T> Send<T, TError>(string op, bool write, Func<Task<ApiResult<T, TError>>> call, Func<TError, Problem?> describe)
    {
        var started = DateTimeOffset.UtcNow;
        try
        {
            var result = await call();
            if (result.TryGetResponse(out var response) && response is not null)
            {
                _log.LogInformation("PayPal {Operation} ok ({Status}) in {Ms} ms", op, (int)result.StatusCode, (DateTimeOffset.UtcNow - started).TotalMilliseconds);
                return response;
            }
            var status = (int)result.StatusCode;
            if (result.StatusCode is >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices)
                throw new PaymentException(502, "paypal_bad_response", "PayPal returned an empty response.", outcomeUnknown: write);
            Problem? p = result.TryGetError(out var err) && err is not null ? describe(err) : null;
            _log.LogWarning("PayPal {Operation} failed: status {Status}, name {Name}, issues {Issues}, debug_id {DebugId}", op, status, p?.Name, p?.Issues, p?.DebugId);
            throw Translate(op, status, p);
        }
        catch (PaymentException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            var s = (int)ex.StatusCode;
            _log.LogError("PayPal {Operation} returned an unreadable body (status {Status})", op, s);
            throw s is >= 200 and < 300
                ? new PaymentException(502, "paypal_unreadable_response", "PayPal answered but the answer could not be read.", outcomeUnknown: write, inner: ex)
                : Translate(op, s, null);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError("PayPal {Operation} timed out", op);
            throw new PaymentException(504, "paypal_timeout", "PayPal did not answer in time.", outcomeUnknown: write, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError("PayPal {Operation} unreachable", op);
            throw new PaymentException(502, "paypal_unreachable", "PayPal could not be reached.", outcomeUnknown: write, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex.InnerException, "PayPal {Operation}: our credentials were not accepted", op);
            throw new PaymentException(502, "paypal_credentials", "The payment provider is unavailable.", inner: ex);
        }
        catch (OperationCanceledException) when (!write)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new PaymentException(504, "paypal_timeout", "PayPal did not answer in time.", outcomeUnknown: true, inner: ex);
        }
    }

    private static PaymentException Translate(string op, int status, Problem? p)
    {
        var code = p?.Name ?? $"HTTP_{status}";
        var detail = $"PayPal rejected {op}: {p?.Message ?? "no detail"}" + (p?.Issues is { Length: > 0 } ? $" [{p.Issues}]" : "");
        return status switch
        {
            400 or 422 => new PaymentException(422, code, detail, p?.DebugId),
            404 => new PaymentException(404, code, detail, p?.DebugId),
            409 => new PaymentException(409, code, detail, p?.DebugId),
            401 or 403 => new PaymentException(502, "paypal_credentials", "The payment provider is unavailable.", p?.DebugId),
            429 => new PaymentException(503, "paypal_rate_limited", "The payment provider is busy, try again shortly.", p?.DebugId),
            _ => new PaymentException(502, "paypal_error", $"The payment provider failed ({status}).", p?.DebugId),
        };
    }
}
