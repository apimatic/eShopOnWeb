using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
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

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The only place that talks to PayPal. Uses the PayPal Server SDK for every call; translates its failures
/// into <see cref="PaymentException"/>. Never logs request bodies (they carry card details).
/// </summary>
public class PayPalGateway : IPayPalGateway
{
    private readonly PayPalServerSdkClient _client;
    private readonly PayPalOptions _options;
    private readonly IAppLogger<PayPalGateway> _logger;

    // Total budget for one gateway call (SDK Timeout is per attempt; this bounds the whole call).
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(90);

    public PayPalGateway(PayPalServerSdkClient client, IOptions<PayPalOptions> options, IAppLogger<PayPalGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    private string Fmt(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
    private Money ToMoney(decimal v) => new() { CurrencyCode = _options.Currency, Value = Fmt(v) };
    private static decimal? Parse(Money? m) =>
        m is not null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    public async Task<PayPalOrderInfo> CreateOrderAsync(string requestId, string invoiceId, decimal amount, CancellationToken ct)
    {
        var order = await Call("CreateOrder", write: true, ct, c => _client.Orders.CreateOrder(new CreateOrderRequest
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
                        ReferenceId = invoiceId,
                        InvoiceId = invoiceId,
                        Amount = new AmountWithBreakdown { CurrencyCode = _options.Currency, Value = Fmt(amount) },
                    },
                ],
            },
        }, cancellationToken: c));
        return new PayPalOrderInfo(order.Id ?? throw Malformed("CreateOrder"), order.Status?.Value ?? string.Empty);
    }

    public async Task<AuthorizeResult> AuthorizeOrderAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct)
    {
        CardRequest cardRequest;
        if (vaultId is not null)
        {
            cardRequest = new CardRequest
            {
                VaultId = vaultId,
                StoredCredential = new CardStoredCredential
                {
                    PaymentInitiator = PaymentInitiator.Customer,
                    PaymentType = StoredPaymentSourcePaymentType.Unscheduled,
                    Usage = StoredPaymentSourceUsageType.Subsequent,
                },
            };
        }
        else
        {
            cardRequest = new CardRequest
            {
                Number = card!.Number,
                Expiry = card.Expiry,
                SecurityCode = card.SecurityCode,
                Name = card.Name,
                BillingAddress = ToAddress(card.BillingAddress),
            };
        }

        var res = await Call("AuthorizeOrder", write: true, ct, c => _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
        {
            Id = payPalOrderId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new OrderAuthorizeRequest { PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest } },
        }, cancellationToken: c));

        var auth = res.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
        var status = res.Status?.Value ?? string.Empty;
        var challenge = res.Status == OrderStatus.PayerActionRequired;
        return new AuthorizeResult(status,
            auth?.Id is null ? null : new AuthorizationInfo(auth.Id, auth.Status?.Value ?? string.Empty, Parse(auth.Amount),
                ParseTime(auth.CreateTime), ParseTime(auth.ExpirationTime)),
            challenge);
    }

    public async Task<AuthorizationInfo?> GetAuthorizationAsync(string authorizationId, CancellationToken ct)
    {
        try
        {
            var a = await Call("GetAuthorizedPayment", write: false, ct,
                c => _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: c));
            return ToAuthorization(a);
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404) { return null; }
    }

    public async Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct)
    {
        var a = await Call("ReauthorizePayment", write: true, ct, c => _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new ReauthorizeRequest { Amount = ToMoney(amount) },
        }, cancellationToken: c));
        return ToAuthorization(a);
    }

    public async Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, string invoiceId, decimal amount, CancellationToken ct)
    {
        var cap = await Call("CaptureAuthorizedPayment", write: true, ct, c => _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new CaptureRequest { Amount = ToMoney(amount), InvoiceId = invoiceId, FinalCapture = true },
        }, cancellationToken: c));
        var info = new CaptureInfo(cap.Id ?? throw Malformed("CaptureAuthorizedPayment"), cap.Status?.Value ?? string.Empty,
            Parse(cap.Amount), Parse(cap.SellerReceivableBreakdown?.PaypalFee), Parse(cap.SellerReceivableBreakdown?.NetAmount));
        if (info.Net is null)
            info = await GetCaptureAsync(info.Id, ct) ?? info;   // breakdown not echoed: read it back
        return info;
    }

    public async Task<CaptureInfo?> GetCaptureAsync(string captureId, CancellationToken ct)
    {
        try
        {
            var cap = await Call("GetCapturedPayment", write: false, ct,
                c => _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: c));
            return new CaptureInfo(cap.Id ?? captureId, cap.Status?.Value ?? string.Empty, Parse(cap.Amount),
                Parse(cap.SellerReceivableBreakdown?.PaypalFee), Parse(cap.SellerReceivableBreakdown?.NetAmount));
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404) { return null; }
    }

    public async Task<CaptureInfo?> FindCaptureForOrderAsync(string payPalOrderId, string invoiceId, CancellationToken ct)
    {
        try
        {
            var order = await Call("GetOrder", write: false, ct,
                c => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: c));
            var cap = order.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault(c => c.InvoiceId is null || c.InvoiceId == invoiceId);
            if (cap?.Id is null) return null;
            return await GetCaptureAsync(cap.Id, ct);
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404) { return null; }
    }

    public async Task<AuthorizationInfo?> FindAuthorizationForOrderAsync(string payPalOrderId, CancellationToken ct)
    {
        try
        {
            var order = await Call("GetOrder", write: false, ct,
                c => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: c));
            var a = order.PurchaseUnits?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault(x => x.Id is not null);
            return a?.Id is null ? null : new AuthorizationInfo(a.Id, a.Status?.Value ?? string.Empty, Parse(a.Amount), ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404) { return null; }
    }

    public async Task<RefundInfo?> FindRefundByCustomIdAsync(string payPalOrderId, string customId, CancellationToken ct)
    {
        try
        {
            var order = await Call("GetOrder", write: false, ct,
                c => _client.Orders.GetOrder(new GetOrderRequest { Id = payPalOrderId }, cancellationToken: c));
            var r = order.PurchaseUnits?.SelectMany(u => u.Payments?.Refunds ?? []).FirstOrDefault(x => x.CustomId == customId && x.Id is not null);
            return r?.Id is null ? null : new RefundInfo(r.Id, r.Status?.Value ?? string.Empty, Parse(r.Amount), r.CustomId);
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404) { return null; }
    }

    public async Task<AuthorizationInfo> VoidAsync(string requestId, string authorizationId, CancellationToken ct)
    {
        var a = await Call("VoidPayment", write: true, ct, c => _client.Payments.VoidPayment(new VoidPaymentRequest
        {
            AuthorizationId = authorizationId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
        }, cancellationToken: c));
        return ToAuthorization(a);
    }

    public async Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal? amount, string customId, CancellationToken ct)
    {
        var r = await Call("RefundCapturedPayment", write: true, ct, c => _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
        {
            CaptureId = captureId,
            PayPalRequestId = requestId,
            Prefer = "return=representation",
            Body = new RefundRequest { Amount = amount is null ? null : ToMoney(amount.Value), CustomId = customId },
        }, cancellationToken: c));
        return new RefundInfo(r.Id ?? throw Malformed("RefundCapturedPayment"), r.Status?.Value ?? string.Empty, Parse(r.Amount), r.CustomId);
    }

    public async Task<VaultedCard> VaultCardAsync(string requestId, string merchantCustomerId, CardInput card, CancellationToken ct)
    {
        var t = await Call("CreatePaymentToken", write: true, ct, c => _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
        {
            PayPalRequestId = requestId,
            Body = new PaymentTokenRequest
            {
                Customer = new Customer { MerchantCustomerId = merchantCustomerId },
                PaymentSource = new PaymentTokenRequestPaymentSource
                {
                    Card = new PaymentTokenRequestCard
                    {
                        Number = card.Number,
                        Expiry = card.Expiry,
                        SecurityCode = card.SecurityCode,
                        Name = card.Name,
                        BillingAddress = ToAddress(card.BillingAddress),
                    },
                },
            },
        }, cancellationToken: c));
        var entity = t.PaymentSource?.Card;
        var fallbackLast4 = new string(card.Number.Where(char.IsDigit).ToArray());
        fallbackLast4 = fallbackLast4.Length >= 4 ? fallbackLast4[^4..] : fallbackLast4;
        return new VaultedCard(t.Id ?? throw Malformed("CreatePaymentToken"),
            entity?.Brand?.Value ?? "UNKNOWN", entity?.LastDigits ?? fallbackLast4, entity?.Expiry ?? card.Expiry);
    }

    public async Task DeleteVaultedCardAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await Call("DeletePaymentToken", write: true, ct, async c =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: c);
                return true;
            });
        }
        catch (PaymentException ex) when (ex.PayPalStatus == 404) { /* already gone: that is the goal */ }
    }

    public async Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct)
    {
        const string format = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        var res = await Call("SearchTransactions", write: false, ct, c => _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
        {
            StartDate = from.UtcDateTime.ToString(format, CultureInfo.InvariantCulture),
            EndDate = to.UtcDateTime.ToString(format, CultureInfo.InvariantCulture),
            Fields = "transaction_info",
            BalanceAffectingRecordsOnly = "N",
            Page = page,
            PageSize = pageSize,
        }, cancellationToken: c));
        var list = (res.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i is not null).Select(i => new PayPalTransaction(
            i!.TransactionId, i.PaypalReferenceId, i.InvoiceId, i.TransactionEventCode, i.TransactionStatus,
            decimal.TryParse(i.TransactionAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) ? a : null,
            i.TransactionAmount?.CurrencyCode,
            decimal.TryParse(i.FeeAmount?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var f) ? f : null,
            ParseTime(i.TransactionInitiationDate))).ToList();
        return new TransactionPage(list, res.Page ?? page, res.TotalPages ?? 1, res.TotalItems ?? list.Count);
    }

    // ---- helpers -------------------------------------------------------------------------------------------

    private static Address? ToAddress(BillingAddressInput? a) => a is null ? null : new Address
    {
        AddressLine1 = a.AddressLine1,
        AddressLine2 = a.AddressLine2,
        AdminArea2 = a.City,
        AdminArea1 = a.State,
        PostalCode = a.PostalCode,
        CountryCode = a.CountryCode,
    };

    private static AuthorizationInfo ToAuthorization(PaymentAuthorization a) =>
        new(a.Id ?? string.Empty, a.Status?.Value ?? string.Empty, Parse(a.Amount), ParseTime(a.CreateTime), ParseTime(a.ExpirationTime));

    private static PaymentException Malformed(string op) =>
        new(502, "paypal_malformed_response", $"PayPal answered {op} without an identifier.", outcomeUnknown: true);

    /// <summary>
    /// Runs one SDK call under the total call budget and translates every SDK failure into a PaymentException.
    /// A write whose outcome cannot be known (transport failure, 5xx, unreadable 2xx) is flagged OutcomeUnknown.
    /// </summary>
    private async Task<T> Call<T>(string op, bool write, CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CallBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning($"PayPal {op} exceeded the call budget.");
            throw new PaymentException(504, "paypal_timeout", $"PayPal did not answer {op} in time.", outcomeUnknown: write, inner: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning($"PayPal {op} returned an unreadable body (HTTP {status}).");
            var success = status is >= 200 and < 300;
            throw new PaymentException(success ? 502 : MapStatus(status), success ? "paypal_unreadable_response" : "paypal_error",
                success ? $"PayPal's answer to {op} could not be read." : $"PayPal rejected {op} (HTTP {status}).",
                outcomeUnknown: write && (success || status >= 500), inner: ex) { PayPalStatus = status };
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var (name, issues, debugId) = Describe(ex);
            _logger.LogWarning($"PayPal {op} failed: HTTP {status} {name} {issues} debug_id={debugId}");
            var message = $"PayPal rejected {op} (HTTP {status})" + (name is null ? "" : $": {name}") + (issues is null ? "." : $" [{issues}].");
            throw new PaymentException(MapStatus(status), "paypal_error", message, outcomeUnknown: write && status >= 500, inner: ex)
            { PayPalStatus = status, PayPalIssues = issues, DebugId = debugId };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning($"PayPal {op} timed out.");
            throw new PaymentException(504, "paypal_timeout", $"PayPal did not answer {op} in time.", outcomeUnknown: write, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning($"PayPal {op} could not complete: connection failure.");
            throw new PaymentException(502, "paypal_unreachable", $"PayPal could not be reached for {op}.", outcomeUnknown: write, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogWarning($"PayPal credentials were refused or missing: {ex.InnerException?.Message}");
            throw new PaymentException(502, "paypal_auth", "The payment provider rejected this application's credentials.", inner: ex);
        }
    }

    // PayPal 401/403 are this application's fault, not the caller's.
    private static int MapStatus(int paypalStatus) => paypalStatus switch
    {
        401 or 403 => 502,
        404 => 404,
        409 => 409,
        >= 400 and < 500 => 422,
        _ => 502,
    };

    private static (string? Name, string? Issues, string? DebugId) Describe(ApiException ex)
    {
        Error? e = null;
        switch (ex)
        {
            case ApiException<CreateOrderError> x: x.Error.TryGetError(out e); break;
            case ApiException<AuthorizeOrderError> x: x.Error.TryGetError(out e); break;
            case ApiException<GetOrderError> x: x.Error.TryGetError(out e); break;
            case ApiException<GetAuthorizedPaymentError> x: x.Error.TryGetError(out e); break;
            case ApiException<ReauthorizePaymentError> x: x.Error.TryGetError(out e); break;
            case ApiException<CaptureAuthorizedPaymentError> x: x.Error.TryGetError(out e); break;
            case ApiException<GetCapturedPaymentError> x: x.Error.TryGetError(out e); break;
            case ApiException<VoidPaymentError> x: x.Error.TryGetError(out e); break;
            case ApiException<RefundCapturedPaymentError> x: x.Error.TryGetError(out e); break;
        }
        if (e is null && ex is ApiException<RawError> raw)
        {
            // Case B operations (transaction search) have no typed body; keep a short, card-free excerpt.
            string text;
            try { text = raw.Error.ReadAsString(); } catch (Exception) { text = string.Empty; }
            return (null, text.Length > 300 ? text[..300] : text, null);
        }
        if (e is null) return (null, null, null);
        var issues = e.Details is { Count: > 0 } d ? string.Join(",", d.Select(i => i.Issue)) : null;
        return (e.Name, issues, e.DebugId);
    }
}
