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
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using PayPalServerSdk.Requests.TransactionSearch;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

// ---- provider-neutral shapes handed to the rest of the application -------------------------------------------

public record CardDetails(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressDetails? BillingAddress);
public record BillingAddressDetails(string? Line1, string? City, string? State, string? PostalCode, string CountryCode);

public record PayPalOrderInfo(string Id, string? Status);

public record AuthorizationInfo(
    string? PayPalOrderId, string? OrderStatus, string? AuthorizationId, string? AuthorizationStatus,
    decimal? Amount, string? Currency, DateTimeOffset? ExpiresAt, string? CardBrand, string? CardLast4, bool PayerActionRequired);

public record CaptureInfo(string Id, string? Status, decimal? Amount, string? Currency, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string? Status, decimal? Amount, string? Currency);
public record VaultedCardInfo(string TokenId, string? CustomerId, string Brand, string Last4, string Expiry, string? Name, string? VerificationStatus);

public record PayPalTransaction(string? TransactionId, string? ReferenceId, string? InvoiceId, string? CustomField,
    string? EventCode, string? Status, decimal? Amount, string? Currency, string? InitiatedAt);
public record TransactionPage(IReadOnlyList<PayPalTransaction> Items, int? TotalPages);

/// <summary>
/// The one place the PayPal Server SDK is called. Every SDK failure is translated here into <see cref="PayPalException"/>
/// carrying only caller-safe text plus PayPal's debug id. Request bodies (which carry card data) are never logged.
/// </summary>
public class PayPalGateway
{
    private const string Representation = "return=representation";
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(90);

    private readonly PayPalServerSdkClient _client;
    private readonly PayPalSettings _settings;
    private readonly ILogger<PayPalGateway> _logger;

    public PayPalGateway(PayPalServerSdkClient client, PayPalSettings settings, ILogger<PayPalGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public string Currency => _settings.Currency;

    public static string FormatAmount(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
    private static decimal? ParseAmount(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    private Money MoneyOf(decimal amount) => new() { CurrencyCode = _settings.Currency, Value = FormatAmount(amount) };

    // ---- orders -------------------------------------------------------------------------------------------

    public Task<PayPalOrderInfo> CreateOrderAsync(string requestId, string invoiceId, string customId, decimal amount) =>
        Write("CreateOrder", ApiOf<CreateOrderError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            var order = await _client.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderRequest
                {
                    Intent = PayPalServerSdk.Models.Enums.CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            ReferenceId = customId,
                            InvoiceId = invoiceId,
                            CustomId = customId,
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.Currency, Value = FormatAmount(amount) },
                        }
                    ],
                },
            }, cancellationToken: ct);
            return new PayPalOrderInfo(order.Id ?? throw new InvalidOperationException("PayPal returned no order id"), order.Status?.Value);
        });

    /// <summary>Puts a hold on the order amount using a card (or a vaulted card). Does not take the money.</summary>
    public Task<AuthorizationInfo> AuthorizeOrderAsync(string paypalOrderId, string requestId, CardDetails? card, string? vaultId) =>
        Write("AuthorizeOrder", ApiOf<AuthorizeOrderError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            var cardRequest = vaultId is not null
                ? new CardRequest { VaultId = vaultId }
                : new CardRequest
                {
                    Number = card!.Number,
                    Expiry = card.Expiry,
                    SecurityCode = card.SecurityCode,
                    Name = card.Name,
                    BillingAddress = card.BillingAddress is null ? null : new Address
                    {
                        AddressLine1 = card.BillingAddress.Line1,
                        AdminArea2 = card.BillingAddress.City,
                        AdminArea1 = card.BillingAddress.State,
                        PostalCode = card.BillingAddress.PostalCode,
                        CountryCode = card.BillingAddress.CountryCode,
                    },
                };
            var r = await _client.Orders.AuthorizeOrder(new AuthorizeOrderRequest
            {
                Id = paypalOrderId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new OrderAuthorizeRequest
                {
                    PaymentSource = new OrderAuthorizeRequestPaymentSource { Card = cardRequest },
                },
            }, cancellationToken: ct);

            var auth = r.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            var actionRequired = r.Status?.Value == "PAYER_ACTION_REQUIRED"
                || (r.Links?.Any(l => l.Rel.Contains("payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);
            return new AuthorizationInfo(r.Id ?? paypalOrderId, r.Status?.Value, auth?.Id, auth?.Status?.Value,
                ParseAmount(auth?.Amount?.Value), auth?.Amount?.CurrencyCode, ParseTime(auth?.ExpirationTime),
                r.PaymentSource?.Card?.Brand?.Value, r.PaymentSource?.Card?.LastDigits, actionRequired);
        });

    /// <summary>Reads a PayPal order back; used to adopt an authorization/capture whose response was lost.</summary>
    public Task<(AuthorizationInfo Auth, IReadOnlyList<string> CaptureIds)> GetOrderAsync(string paypalOrderId) =>
        Read("GetOrder", ApiOf<GetOrderError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            var o = await _client.Orders.GetOrder(new GetOrderRequest { Id = paypalOrderId }, cancellationToken: ct);
            var pay = o.PurchaseUnits?.FirstOrDefault()?.Payments;
            var auth = pay?.Authorizations?.FirstOrDefault();
            var info = new AuthorizationInfo(o.Id ?? paypalOrderId, o.Status?.Value, auth?.Id, auth?.Status?.Value,
                ParseAmount(auth?.Amount?.Value), auth?.Amount?.CurrencyCode, ParseTime(auth?.ExpirationTime), null, null,
                o.Status?.Value == "PAYER_ACTION_REQUIRED");
            return (info, (IReadOnlyList<string>)(pay?.Captures?.Select(c => c.Id).Where(i => i != null).Select(i => i!).ToList() ?? new List<string>()));
        });

    // ---- authorizations / captures / refunds --------------------------------------------------------------

    public Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId) =>
        Read("GetAuthorizedPayment", Payments<GetAuthorizedPaymentError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
            return ToAuth(a, authorizationId);
        });

    public Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, string requestId, decimal amount) =>
        Write("ReauthorizePayment", Payments<ReauthorizePaymentError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            var a = await _client.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new ReauthorizeRequest { Amount = MoneyOf(amount) },
            }, cancellationToken: ct);
            return ToAuth(a, authorizationId);
        });

    public Task<AuthorizationInfo> VoidAsync(string authorizationId, string requestId) =>
        Write("VoidPayment", Payments<VoidPaymentError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            // With return=minimal PayPal answers 204; read the state back instead of trusting the body.
            await _client.Payments.VoidPayment(new VoidPaymentRequest { AuthorizationId = authorizationId, PayPalRequestId = requestId }, cancellationToken: ct);
            var a = await _client.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = authorizationId }, cancellationToken: ct);
            return ToAuth(a, authorizationId);
        });

    public Task<CaptureInfo> CaptureAsync(string authorizationId, string requestId, decimal amount, string invoiceId) =>
        Write("CaptureAuthorizedPayment", Payments<CaptureAuthorizedPaymentError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            var c = await _client.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
            {
                AuthorizationId = authorizationId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new CaptureRequest { Amount = MoneyOf(amount), FinalCapture = true, InvoiceId = invoiceId },
            }, cancellationToken: ct);
            return ToCapture(c);
        });

    public Task<CaptureInfo> GetCaptureAsync(string captureId) =>
        Read("GetCapturedPayment", Payments<GetCapturedPaymentError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
            ToCapture(await _client.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct)));

    public Task<RefundInfo> RefundAsync(string captureId, string requestId, decimal amount, string invoiceId) =>
        Write("RefundCapturedPayment", Payments<RefundCapturedPaymentError>(e => e.TryGetError(out var x) ? Describe(x) : null), async ct =>
        {
            var r = await _client.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = captureId,
                PayPalRequestId = requestId,
                Prefer = Representation,
                Body = new RefundRequest { Amount = MoneyOf(amount), InvoiceId = invoiceId },
            }, cancellationToken: ct);
            return new RefundInfo(r.Id ?? throw new InvalidOperationException("PayPal returned no refund id"), r.Status?.Value,
                ParseAmount(r.Amount?.Value), r.Amount?.CurrencyCode);
        });

    // ---- vault --------------------------------------------------------------------------------------------

    public Task<VaultedCardInfo> SaveCardAsync(string customerId, string requestId, CardDetails card) =>
        Write("CreatePaymentToken", Vault<CreatePaymentTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null), async ct =>
        {
            var t = await _client.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
            {
                PayPalRequestId = requestId,
                Body = new PaymentTokenRequest
                {
                    Customer = new Customer { Id = customerId },
                    PaymentSource = new PaymentTokenRequestPaymentSource
                    {
                        Card = new PaymentTokenRequestCard
                        {
                            Number = card.Number,
                            Expiry = card.Expiry,
                            SecurityCode = card.SecurityCode,
                            Name = card.Name,
                            BillingAddress = card.BillingAddress is null ? null : new Address
                            {
                                AddressLine1 = card.BillingAddress.Line1,
                                AdminArea2 = card.BillingAddress.City,
                                AdminArea1 = card.BillingAddress.State,
                                PostalCode = card.BillingAddress.PostalCode,
                                CountryCode = card.BillingAddress.CountryCode,
                            },
                        },
                    },
                },
            }, cancellationToken: ct);
            return ToVaulted(t);
        });

    /// <summary>All of the customer's vaulted cards (PayPal caps this at 5 per page, 10 pages). The flag is false when cut short.</summary>
    public Task<(IReadOnlyList<VaultedCardInfo> Cards, bool Complete)> ListCardsAsync(string customerId) =>
        Read("ListCustomerPaymentTokens", Vault<ListCustomerPaymentTokensError>(e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null), async ct =>
        {
            var cards = new List<VaultedCardInfo>();
            const int pageSize = 5, maxPage = 10;
            for (var page = 1; page <= maxPage; page++)
            {
                var r = await _client.Vault.ListCustomerPaymentTokens(new ListCustomerPaymentTokensRequest
                {
                    CustomerId = customerId,
                    PageSize = pageSize,
                    Page = page,
                    TotalRequired = true,
                }, cancellationToken: ct);
                cards.AddRange((r.PaymentTokens ?? []).Select(ToVaulted));
                var totalPages = r.TotalPages ?? page;
                if (page >= totalPages) return ((IReadOnlyList<VaultedCardInfo>)cards, true);
            }
            return ((IReadOnlyList<VaultedCardInfo>)cards, false);
        });

    /// <summary>Deletes a vaulted card. A token PayPal no longer knows counts as deleted.</summary>
    public async Task DeleteCardAsync(string tokenId)
    {
        try
        {
            await Write<bool>("DeletePaymentToken", Vault<DeletePaymentTokenError>(e => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null), async ct =>
            {
                await _client.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = tokenId }, cancellationToken: ct);
                return true;
            });
        }
        catch (PayPalException ex) when (ex.ProviderStatus == 404)
        {
            _logger.LogInformation("PayPal vault token already gone ({Operation})", ex.Operation);
        }
    }

    // ---- reporting ----------------------------------------------------------------------------------------

    public Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken callerToken) =>
        Read("SearchTransactions", Raw(), async ct =>
        {
            var r = await _client.TransactionSearch.SearchTransactions(new SearchTransactionsRequest
            {
                StartDate = start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                EndDate = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                BalanceAffectingRecordsOnly = "N",
                PageSize = 100,
                Page = page,
            }, cancellationToken: ct);
            var items = (r.TransactionDetails ?? []).Select(d => d.TransactionInfo).Where(i => i != null).Select(i => new PayPalTransaction(
                i!.TransactionId, i.PaypalReferenceId, i.InvoiceId, i.CustomField, i.TransactionEventCode, i.TransactionStatus,
                ParseAmount(i.TransactionAmount?.Value), i.TransactionAmount?.CurrencyCode,
                i.TransactionInitiationDate)).ToList();
            return new TransactionPage(items, r.TotalPages);
        }, callerToken);

    // ---- helpers ------------------------------------------------------------------------------------------

    private static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static AuthorizationInfo ToAuth(PaymentAuthorization a, string fallbackId) =>
        new(null, null, a.Id ?? fallbackId, a.Status?.Value, ParseAmount(a.Amount?.Value), a.Amount?.CurrencyCode,
            ParseTime(a.ExpirationTime), null, null, false);

    private static CaptureInfo ToCapture(CapturedPayment c) =>
        new(c.Id ?? throw new InvalidOperationException("PayPal returned no capture id"), c.Status?.Value,
            ParseAmount(c.Amount?.Value), c.Amount?.CurrencyCode,
            ParseAmount(c.SellerReceivableBreakdown?.PaypalFee?.Value), ParseAmount(c.SellerReceivableBreakdown?.NetAmount?.Value));

    private static VaultedCardInfo ToVaulted(PaymentTokenResponse t)
    {
        var c = t.PaymentSource?.Card;
        return new VaultedCardInfo(t.Id ?? throw new InvalidOperationException("PayPal returned no payment token id"),
            t.Customer?.Id, c?.Brand?.Value ?? "UNKNOWN", c?.LastDigits ?? string.Empty, c?.Expiry ?? string.Empty, c?.Name,
            c?.VerificationStatus?.Value);
    }

    private sealed record ProviderError(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

    private static ProviderError Describe(Error e) =>
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToList());
    private static ProviderError Describe(ErrorPaymentMethodTokens e) =>
        new(e.Name, e.Message, e.DebugId, (e.Details ?? []).Select(d => d.Issue).ToList());

    // Reader factories: one per operation family so every call goes through the same catch ladder.
    private sealed record Reader(Func<Exception, (int Status, ProviderError? Error)?> Read);

    private static Reader ApiOf<TErr>(Func<TErr, ProviderError?> read) where TErr : ApiError =>
        new(ex => ex is ApiException<TErr> a ? ((int)a.StatusCode, read(a.Error)) : null);
    private static Reader Payments<TErr>(Func<TErr, ProviderError?> read) where TErr : ApiError => ApiOf(read);
    private static Reader Vault<TErr>(Func<TErr, ProviderError?> read) where TErr : ApiError => ApiOf(read);
    private static Reader Raw() =>
        new(ex => ex is ApiException<RawError> a ? ((int)a.StatusCode, null) : null);

    private Task<T> Read<T>(string op, Reader reader, Func<CancellationToken, Task<T>> call, CancellationToken caller = default) =>
        Execute(op, reader, call, caller, TimeSpan.FromSeconds(60));

    /// <summary>A write runs on its own budget, never on the caller's abort token, so a hang-up cannot cut a call PayPal is carrying out.</summary>
    private Task<T> Write<T>(string op, Reader reader, Func<CancellationToken, Task<T>> call) =>
        Execute(op, reader, call, CancellationToken.None, WriteBudget);

    private async Task<T> Execute<T>(string op, Reader reader, Func<CancellationToken, Task<T>> call, CancellationToken caller, TimeSpan budget)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException && reader.Read(ex) is { } hit)
        {
            var e = hit.Error;
            _logger.LogWarning("PayPal {Operation} rejected: status {Status} name {Name} debug_id {DebugId} issues {Issues}",
                op, hit.Status, e?.Name, e?.DebugId, string.Join(",", e?.Issues ?? []));
            throw new PayPalException(op, hit.Status, e?.Name, Safe(op, e), e?.Issues, e?.DebugId, false, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            var success = status is >= 200 and < 300;
            _logger.LogError("PayPal {Operation} returned an unreadable body (status {Status})", op, status);
            throw new PayPalException(op, status, null, $"PayPal returned a response for {op} that could not be processed.",
                null, null, success, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("PayPal {Operation} failed with status {Status}", op, (int)ex.StatusCode);
            throw new PayPalException(op, (int)ex.StatusCode, null, $"PayPal rejected {op}.", null, null, false, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("PayPal {Operation} outcome unknown: {Kind}", op, ex.GetType().Name);
            throw new PayPalException(op, null, null, $"PayPal did not answer {op}; the outcome is unknown. Repeat the request to settle it.",
                null, null, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal credentials were rejected or missing during {Operation}", op);
            throw new PayPalException(op, null, null, "The payment provider is currently unavailable.", null, null, false, ex);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new PayPalException(op, null, null, $"PayPal {op} exceeded its time budget; the outcome is unknown.", null, null, true, null);
        }
    }

    private static string Safe(string op, ProviderError? e)
    {
        if (e is null || string.IsNullOrWhiteSpace(e.Message)) return $"PayPal rejected {op}.";
        var issues = e.Issues.Count > 0 ? $" (issues: {string.Join(", ", e.Issues)})" : "";
        return $"PayPal rejected {op}: {e.Message}{issues}";
    }
}
