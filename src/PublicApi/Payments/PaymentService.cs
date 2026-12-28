using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using EshopOrder = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using EshopAddress = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLine(int CatalogItemId, int Quantity);
public record PayInput(CardDetails? Card, int? PaymentMethodId);

public class PaymentService
{
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthorizeAge = TimeSpan.FromDays(29);

    private readonly CatalogContext _db;
    private readonly PayPalGateway _paypal;
    private readonly SavedCardService _cards;
    private readonly PayPalOptions _options;
    private readonly KeyedLock _lock;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, PayPalGateway paypal, SavedCardService cards, PayPalOptions options,
        KeyedLock @lock, TimeProvider clock, ILogger<PaymentService> logger)
    {
        _db = db; _paypal = paypal; _cards = cards; _options = options; _lock = @lock; _clock = clock; _logger = logger;
    }

    private DateTimeOffset Now => _clock.GetUtcNow();
    private static string OrderKey(int orderId) => $"order:{orderId}";
    private static string CustomId(int orderId) => $"ESHOP-{orderId}";
    /// <summary>Makes PayPal request ids / invoice ids unique per order row: another database (or an earlier run) that also
    /// has an "order 1" in the same PayPal account must not replay or collide with this order's requests.</summary>
    private static string Stamp(Payment p) => p.CreatedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
    private static string InvoiceId(Payment p) => $"ESHOP-{p.OrderId}-{Stamp(p)}";

    // ======================================================================= orders

    public async Task<OrderView> CreateOrderAsync(string buyer, IReadOnlyList<OrderLine>? lines, EshopAddress? shipTo, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0 || lines.Count > 50) throw PaymentException.Invalid("items must contain 1-50 lines.");
        if (lines.Any(l => l.Quantity is < 1 or > 1000)) throw PaymentException.Invalid("quantity must be 1-1000.");
        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLine(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = merged.Select(m =>
        {
            var c = catalog[m.CatalogItemId];
            var ordered = new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrWhiteSpace(c.PictureUri) ? "n/a" : c.PictureUri);
            return new OrderItem(ordered, c.Price, m.Quantity); // price always from the catalog, never from the caller
        }).ToList();

        var order = new EshopOrder(buyer, shipTo ?? new EshopAddress("n/a", "n/a", "n/a", "n/a", "n/a"), items);
        var total = order.Total();
        if (total <= 0) throw PaymentException.Invalid("The order total must be positive.");
        if (!_options.IsRepresentable(total))
            throw PaymentException.Unprocessable("AMOUNT_NOT_REPRESENTABLE", $"The total has more decimals than {_options.Currency} allows.");

        var payment = new Payment { Order = order, BuyerId = buyer, Currency = _options.Currency!, Amount = total, State = PaymentState.AwaitingPayment };
        _db.Payments.Add(payment); // saves the order with it, in one unit
        await _db.SaveChangesAsync(ct);
        return ToView(payment, order);
    }

    public async Task<List<OrderView>> MyOrdersAsync(string buyer, CancellationToken ct)
    {
        var payments = await _db.Payments.AsNoTracking().Include(p => p.Refunds).Include(p => p.Order!).ThenInclude(o => o.OrderItems)
            .Where(p => p.BuyerId == buyer).OrderByDescending(p => p.OrderId).ToListAsync(ct);
        return payments.Select(p => ToView(p, p.Order!)).ToList();
    }

    private async Task<Payment> LoadAsync(int orderId, string? owner, CancellationToken ct)
    {
        var p = await _db.Payments.Include(p => p.Refunds).Include(p => p.Order!).ThenInclude(o => o.OrderItems)
            .FirstOrDefaultAsync(x => x.OrderId == orderId && (owner == null || x.BuyerId == owner), ct);
        // another shopper's order answers exactly like a missing one
        return p ?? throw PaymentException.NotFound("Order");
    }

    // ======================================================================= pay (authorize)

    public Task<OrderView> PayAsync(string buyer, int orderId, PayInput input, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            var p = await LoadAsync(orderId, buyer, CancellationToken.None);
            if (p.AuthorizationId != null && p.State != PaymentState.Voided)
                return ToView(p, p.Order!); // already paid: a double click or repeat is the same success
            if (p.State is not (PaymentState.AwaitingPayment or PaymentState.PaymentFailed))
                throw PaymentException.Conflict("ORDER_NOT_PAYABLE", $"The order is {p.State} and cannot be paid.");

            if ((input.Card == null) == (input.PaymentMethodId == null))
                throw PaymentException.Invalid("Provide either card details or paymentMethodId, not both and not neither.");

            CardRequest sdkCard;
            SavedPaymentMethod? saved = null;
            if (input.PaymentMethodId is int pmId)
            {
                saved = await _cards.GetOwnedActiveAsync(buyer, pmId, CancellationToken.None)
                        ?? throw PaymentException.NotFound("Saved card");
                sdkCard = new CardRequest { VaultId = saved.PayPalTokenId };
            }
            else
            {
                var expiry = input.Card!.Validate(requireSecurityCode: true);
                sdkCard = new CardRequest
                {
                    Name = input.Card.Name,
                    Number = input.Card.NormalizedNumber,
                    Expiry = expiry,
                    SecurityCode = input.Card.SecurityCode,
                    BillingAddress = input.Card.BillingAddress?.ToSdk()
                };
            }

            var amount = _options.FormatAmount(p.Amount);
            var currency = p.Currency;
            try
            {
                // 1. PayPal order (intent AUTHORIZE, no payment source - card data goes only into step 2)
                if (p.PayPalOrderId == null)
                {
                    var created = await WithSettle(() => _paypal.CreateOrder($"eshop-o{orderId}-{Stamp(p)}-a{p.Attempt}-create", amount, currency, CustomId(orderId), CancellationToken.None));
                    p.PayPalOrderId = created.Id ?? throw new PaymentException(HttpStatusCode.BadGateway, "PAYPAL_UNEXPECTED", "PayPal returned no order id.");
                    p.PayPalOrderStatus = created.Status?.Value;
                    await _db.SaveChangesAsync(CancellationToken.None);
                }

                // 2. authorize with the card: a hold, nothing is taken
                IReadOnlyList<PurchaseUnit>? units;
                OrderStatus? status;
                CardResponse? cardResp = null;
                try
                {
                    var r = await WithSettle(() => _paypal.AuthorizeOrder(p.PayPalOrderId!, $"eshop-o{orderId}-{Stamp(p)}-a{p.Attempt}-authorize", sdkCard, CancellationToken.None));
                    units = r.PurchaseUnits; status = r.Status; cardResp = r.PaymentSource?.Card;
                    if (IsPayerActionRequired(status, r.Links))
                        throw PayerAction(p);
                }
                catch (ProviderFailure f) when (f.HasIssue("ORDER_ALREADY_AUTHORIZED") || f.OutcomeUnknown)
                {
                    // PayPal's own record settles it: is there an authorization on this order?
                    var o = await _paypal.GetOrder(p.PayPalOrderId!, CancellationToken.None);
                    units = o.PurchaseUnits; status = o.Status;
                    if (FindAuthorization(units) == null) throw;
                }

                var auth = FindAuthorization(units);
                if (auth == null)
                    throw new PaymentException(HttpStatusCode.UnprocessableEntity, "AUTHORIZATION_NOT_CREATED", "PayPal did not create an authorization for this order.");

                // 3. what PayPal holds must equal the order total to the cent
                if (!AmountEquals(auth.Amount, p.Amount, currency))
                {
                    _logger.LogError("Authorization {AuthorizationId} for order {OrderId} holds a different amount than the order total; voiding", auth.Id, orderId);
                    await TryVoid(auth.Id, p);
                    throw PaymentException.Unprocessable("AMOUNT_MISMATCH", "PayPal's hold did not match the order total; it was released. Nothing was charged.");
                }
                if (auth.Status == null || !auth.Status.Is("CREATED"))
                {
                    await TryVoid(auth.Id, p);
                    throw PaymentException.Unprocessable("AUTHORIZATION_NOT_ACTIVE", $"PayPal did not activate the authorization (status {auth.Status?.Value ?? "unknown"}); it was released.");
                }

                p.AuthorizationId = auth.Id;
                p.AuthorizationStatus = auth.Status.Value;
                p.AuthorizedAmount = p.Amount;
                p.AuthorizedAt = Now;
                p.AuthorizationCreatedAt = Now;
                p.AuthorizationExpiresAt = ParseTime(auth.ExpirationTime);
                p.PayPalOrderStatus = status?.Value;
                p.State = PaymentState.Authorized;
                p.LastError = null;
                p.SavedPaymentMethodId = saved?.Id;
                p.CardBrand = saved?.Brand ?? cardResp?.Brand?.Value;
                p.CardLast4 = saved?.Last4 ?? cardResp?.LastDigits;
                await _db.SaveChangesAsync(CancellationToken.None);
                _logger.LogInformation("Order {OrderId} authorized: PayPal authorization {AuthorizationId}", orderId, p.AuthorizationId);
                return ToView(p, p.Order!);
            }
            catch (PaymentException ex) when (ex is not ProviderFailure { OutcomeUnknown: true } && p.AuthorizationId == null)
            {
                // a definitive refusal: the next attempt gets fresh PayPal request ids (a new card is not met with a cached failure)
                p.State = PaymentState.PaymentFailed;
                p.LastError = Trunc(ex.Message);
                if (p.PayPalOrderId != null) { p.Attempt++; p.PayPalOrderId = null; }
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        });

    private PaymentException PayerAction(Payment p)
    {
        _logger.LogWarning("Order {OrderId}: PayPal requires the shopper to approve in a browser; not supported", p.OrderId);
        return PaymentException.Unprocessable("PAYER_ACTION_REQUIRED",
            "PayPal requires the shopper to approve this card payment in a browser (e.g. 3-D Secure); that flow is not supported by this API.");
    }

    private static bool IsPayerActionRequired(OrderStatus? status, IReadOnlyList<LinkDescription>? links) =>
        (status != null && status.Is("PAYER_ACTION_REQUIRED")) ||
        (links?.Any(l => (l.Rel ?? "").Contains("payer-action", StringComparison.OrdinalIgnoreCase)) ?? false);

    private static AuthorizationWithAdditionalData? FindAuthorization(IReadOnlyList<PurchaseUnit>? units) =>
        units?.SelectMany(u => u.Payments?.Authorizations ?? []).FirstOrDefault();

    private async Task TryVoid(string? authorizationId, Payment p)
    {
        if (authorizationId == null) return;
        try { await _paypal.Void(authorizationId, $"eshop-o{p.OrderId}-{Stamp(p)}-voidwrong", CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "Could not void authorization {AuthorizationId}", authorizationId); }
    }

    /// <summary>One retry of the same call (same PayPal request id) when the outcome was unknown: PayPal answers a replay with the original result.</summary>
    private static async Task<T> WithSettle<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ProviderFailure f) when (f.OutcomeUnknown) { return await call(); }
    }

    private static async Task WithSettle(Func<Task> call)
    {
        try { await call(); }
        catch (ProviderFailure f) when (f.OutcomeUnknown) { await call(); }
    }

    // ======================================================================= fulfil (capture)

    public Task<OrderView> FulfilAsync(int orderId, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            var p = await LoadAsync(orderId, null, CancellationToken.None);
            if (p.CaptureId != null && p.State is PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded)
                return ToView(p, p.Order!); // already fulfilled
            if (p.State != PaymentState.Authorized || p.AuthorizationId == null)
                throw PaymentException.Conflict("ORDER_NOT_AUTHORIZED", $"The order is {p.State}; only an authorized order can be fulfilled.");

            var amount = _options.FormatAmount(p.Amount);
            var auth = await _paypal.GetAuthorization(p.AuthorizationId, CancellationToken.None);
            p.AuthorizationStatus = auth.Status?.Value ?? p.AuthorizationStatus;

            if (auth.Status != null && auth.Status.Is("VOIDED"))
            {
                p.State = PaymentState.Voided;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw PaymentException.Conflict("AUTHORIZATION_VOIDED", "The authorization was voided at PayPal; the order cannot be fulfilled. Ask the shopper to pay again.");
            }

            CapturedPayment? capture = null;
            if (auth.Status != null && auth.Status.Is("CAPTURED"))
            {
                capture = await RecoverCapture(p, amount); // captured earlier but never recorded here
            }
            else
            {
                await RenewIfStale(p, auth);
                try
                {
                    capture = await WithSettle(() => _paypal.Capture(p.AuthorizationId!, $"eshop-o{orderId}-{Stamp(p)}-capture", amount, p.Currency, InvoiceId(p), CancellationToken.None));
                }
                catch (ProviderFailure f)
                {
                    var again = await _paypal.GetAuthorization(p.AuthorizationId!, CancellationToken.None);
                    if (again.Status != null && again.Status.Is("CAPTURED"))
                        capture = await RecoverCapture(p, amount);
                    else if (again.Status != null && again.Status.Is("VOIDED"))
                        throw PaymentException.Conflict("AUTHORIZATION_VOIDED", "The authorization was voided at PayPal; the order cannot be fulfilled.");
                    else if (!f.OutcomeUnknown && IsExpiryRefusal(f, again))
                        throw NotRenewable(p, again, "PayPal refused the capture because the authorization has expired");
                    else
                        throw;
                }
            }

            if (capture?.Id == null)
                throw new PaymentException(HttpStatusCode.BadGateway, "PAYPAL_UNEXPECTED", "PayPal did not return a capture.");
            await ApplyCapture(p, capture);
            return ToView(p, p.Order!);
        });

    private async Task<CapturedPayment> RecoverCapture(Payment p, string amount)
    {
        try
        {
            // the same request id returns the original capture
            return await _paypal.Capture(p.AuthorizationId!, $"eshop-o{p.OrderId}-{Stamp(p)}-capture", amount, p.Currency, InvoiceId(p), CancellationToken.None);
        }
        catch (ProviderFailure)
        {
            var o = await _paypal.GetOrder(p.PayPalOrderId ?? throw new PaymentException(HttpStatusCode.BadGateway, "PAYPAL_UNEXPECTED", "No PayPal order id to recover the capture from."), CancellationToken.None);
            var c = o.PurchaseUnits?.SelectMany(u => u.Payments?.Captures ?? []).FirstOrDefault()
                    ?? throw new PaymentException(HttpStatusCode.BadGateway, "PAYPAL_UNEXPECTED", "The authorization is captured at PayPal but the capture could not be found.");
            return await _paypal.GetCapture(c.Id!, CancellationToken.None);
        }
    }

    private async Task RenewIfStale(Payment p, PaymentAuthorization auth)
    {
        var now = Now;
        var expires = ParseTime(auth.ExpirationTime) ?? p.AuthorizationExpiresAt;
        var original = p.AuthorizationCreatedAt ?? p.AuthorizedAt ?? now;
        var lastHold = p.AuthorizedAt ?? original;
        if (expires != null) p.AuthorizationExpiresAt = expires;

        if (expires != null && now >= expires)
            throw NotRenewable(p, auth, "the authorization has expired");
        if (now - lastHold <= HonorPeriod)
            return; // still inside the honor period: the funds are guaranteed, capture directly
        if (now - original > MaxReauthorizeAge)
            throw NotRenewable(p, auth, "the authorization is older than PayPal allows renewing (29 days)");

        try
        {
            var n = p.ReauthorizationCount + 1;
            var renewed = await WithSettle(() => _paypal.Reauthorize(p.AuthorizationId!, $"eshop-o{p.OrderId}-{Stamp(p)}-reauth-{n}", _options.FormatAmount(p.Amount), p.Currency, CancellationToken.None));
            if (!string.IsNullOrEmpty(renewed.Id)) p.AuthorizationId = renewed.Id;
            p.ReauthorizationCount = n;
            p.AuthorizedAt = Now;
            p.AuthorizationExpiresAt = ParseTime(renewed.ExpirationTime) ?? p.AuthorizationExpiresAt;
            p.AuthorizationStatus = renewed.Status?.Value ?? p.AuthorizationStatus;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId}: authorization renewed ({Count})", p.OrderId, n);
        }
        catch (ProviderFailure f) when (!f.OutcomeUnknown && f.ProviderStatus is >= 400 and < 500 && f.ProviderStatus is not (401 or 403 or 429))
        {
            throw NotRenewable(p, auth, $"PayPal refused to renew it ({string.Join(", ", f.Issues.DefaultIfEmpty(f.ProviderName ?? "refused"))})");
        }
    }

    private bool IsExpiryRefusal(ProviderFailure f, PaymentAuthorization current) =>
        f.ProviderStatus is 400 or 404 or 409 or 422 &&
        (f.Issues.Any(i => i.Contains("EXPIRED", StringComparison.OrdinalIgnoreCase)) ||
         (ParseTime(current.ExpirationTime) is { } e && e <= Now));

    private static PaymentException NotRenewable(Payment p, PaymentAuthorization auth, string reason) =>
        PaymentException.Conflict("AUTHORIZATION_NOT_RENEWABLE",
            $"Order {p.OrderId} cannot be fulfilled: {reason}. PayPal authorization {p.AuthorizationId} (expires {auth.ExpirationTime ?? p.AuthorizationExpiresAt?.ToString("O") ?? "unknown"}) can no longer be renewed. " +
            $"Operator action: cancel the order (POST /api/orders/{p.OrderId}/cancel) and ask the shopper to place and pay a new order. No money has been taken.");

    private async Task ApplyCapture(Payment p, CapturedPayment c)
    {
        var b = c.SellerReceivableBreakdown;
        if (b?.PaypalFee == null && c.Id != null)
        {
            try { c = await _paypal.GetCapture(c.Id, CancellationToken.None); b = c.SellerReceivableBreakdown; } catch (ProviderFailure) { /* fee not yet reported */ }
        }
        p.CaptureId = c.Id;
        p.CaptureStatus = c.Status?.Value;
        p.CapturedAmount = Dec(c.Amount) ?? p.Amount;
        p.PayPalFee = Dec(b?.PaypalFee);
        p.NetAmount = Dec(b?.NetAmount);
        p.CapturedAt = Now;
        p.AuthorizationStatus = "CAPTURED";
        p.State = PaymentState.Captured;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Order {OrderId} captured: capture {CaptureId} status {Status}", p.OrderId, p.CaptureId, p.CaptureStatus);
    }

    // ======================================================================= cancel (void)

    public Task<OrderView> CancelAsync(int orderId, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            var p = await LoadAsync(orderId, null, CancellationToken.None);
            switch (p.State)
            {
                case PaymentState.Voided:
                    return ToView(p, p.Order!);
                case PaymentState.Captured or PaymentState.PartiallyRefunded or PaymentState.Refunded:
                    throw PaymentException.Conflict("ORDER_ALREADY_FULFILLED", "The order is already fulfilled; refund it instead (POST /api/orders/{id}/refunds).");
                case PaymentState.Authorized:
                    try
                    {
                        await WithSettle(() => _paypal.Void(p.AuthorizationId!, $"eshop-o{orderId}-{Stamp(p)}-void", CancellationToken.None));
                    }
                    catch (ProviderFailure)
                    {
                        // PayPal's record decides (a void answers with an empty body the SDK cannot always read)
                        var a = await _paypal.GetAuthorization(p.AuthorizationId!, CancellationToken.None);
                        if (a.Status != null && a.Status.Is("CAPTURED"))
                            throw PaymentException.Conflict("ORDER_ALREADY_FULFILLED", "The funds were already captured at PayPal; refund the order instead.");
                        if (a.Status == null || !a.Status.Is("VOIDED")) throw;
                    }
                    p.AuthorizationStatus = "VOIDED";
                    break;
            }
            p.State = PaymentState.Voided;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} cancelled; hold released", orderId);
            return ToView(p, p.Order!);
        });

    // ======================================================================= refunds

    public Task<(OrderView Order, PaymentRefund Refund)> RefundAsync(string buyer, int orderId, string callerKey, decimal? amount, string? note, CancellationToken ct) =>
        _lock.RunAsync(OrderKey(orderId), async () =>
        {
            if (string.IsNullOrWhiteSpace(callerKey) || callerKey.Length > 100)
                throw PaymentException.Invalid("An idempotency key (1-100 characters) is required.");
            if (note is { Length: > 255 }) throw PaymentException.Invalid("note must be at most 255 characters.");
            var p = await LoadAsync(orderId, buyer, CancellationToken.None);

            var row = p.Refunds.FirstOrDefault(r => r.CallerKey == callerKey);
            if (row != null)
            {
                if (amount != null && amount.Value != row.Amount)
                    throw PaymentException.Conflict("IDEMPOTENCY_KEY_REUSED", "This idempotency key was already used for a different refund amount.");
            }
            else
            {
                if (p.CaptureId == null || p.State is not (PaymentState.Captured or PaymentState.PartiallyRefunded))
                    throw PaymentException.Conflict("ORDER_NOT_REFUNDABLE", p.State == PaymentState.Refunded
                        ? "The order is already fully refunded." : $"The order is {p.State}; only a fulfilled order can be refunded.");
                var refundable = (p.CapturedAmount ?? 0m) - p.RefundedAmount;
                var amt = amount ?? refundable;
                if (amt <= 0 || !_options.IsRepresentable(amt)) throw PaymentException.Invalid("amount must be positive with at most " + _options.CurrencyDecimals + " decimals.");
                if (amt > refundable)
                    throw PaymentException.Unprocessable("REFUND_EXCEEDS_CAPTURED", $"At most {_options.FormatAmount(refundable)} {p.Currency} can still be refunded on this order.");

                // reserved before PayPal is called, so concurrent/partial refunds can never exceed what was captured
                row = new PaymentRefund { PaymentId = p.Id, CallerKey = callerKey, Amount = amt, Note = note, Status = "PENDING" };
                p.Refunds.Add(row);
                await _db.SaveChangesAsync(CancellationToken.None);
            }

            if (row.RefundId == null || row.Status == "PENDING")
            {
                var requestId = $"eshop-o{orderId}-{Stamp(p)}-refund-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callerKey)))[..24].ToLowerInvariant();
                PayPalServerSdk.Models.Refund r;
                try
                {
                    r = await WithSettle(() => _paypal.Refund(p.CaptureId!, requestId, _options.FormatAmount(row.Amount), p.Currency, CustomId(orderId), row.Note, CancellationToken.None));
                }
                catch (ProviderFailure f) when (!f.OutcomeUnknown)
                {
                    row.Status = "FAILED"; // a definitive refusal frees the reserved amount
                    await _db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                row.RefundId = r.Id;
                row.Status = r.Status?.Value ?? "COMPLETED";
                row.PayPalFee = Dec(r.SellerPayableBreakdown?.PaypalFee);
                row.NetAmount = Dec(r.SellerPayableBreakdown?.NetAmount);
            }

            p.State = p.RefundedAmount >= (p.CapturedAmount ?? 0m) ? PaymentState.Refunded : PaymentState.PartiallyRefunded;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Amount}", orderId, row.RefundId, row.Amount);
            return (ToView(p, p.Order!), row);
        });

    // ======================================================================= helpers / views

    private static decimal? Dec(Money? m) =>
        m?.Value != null && decimal.TryParse(m.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static bool AmountEquals(Money? m, decimal expected, string currency) =>
        m != null && string.Equals(m.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase) && Dec(m) == expected;

    private static DateTimeOffset? ParseTime(string? s) =>
        s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Trunc(string s) => s.Length <= 480 ? s : s[..480];

    private static OrderView ToView(Payment p, EshopOrder o)
    {
        var refunded = p.RefundedAmount;
        return new OrderView
        {
            OrderId = p.OrderId,
            OrderDate = o.OrderDate,
            Total = p.Amount,
            Currency = p.Currency,
            Items = o.OrderItems.Select(i => new OrderItemView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(),
            Payment = new PaymentView
            {
                State = p.State.ToString(),
                CardBrand = p.CardBrand,
                CardLast4 = p.CardLast4,
                LastError = p.LastError,
                PayPalOrderId = p.PayPalOrderId,
                AuthorizationId = p.AuthorizationId,
                AuthorizationStatus = p.AuthorizationStatus,
                AuthorizationExpiresAt = p.AuthorizationExpiresAt,
                CaptureId = p.CaptureId,
                CaptureStatus = p.CaptureStatus,
                CapturedAmount = p.CapturedAmount,
                PayPalFee = p.PayPalFee,
                NetAmount = p.NetAmount,
                RefundedAmount = refunded,
                RefundableAmount = p.CaptureId == null ? 0 : Math.Max(0, (p.CapturedAmount ?? 0) - refunded),
                Refunds = p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView(r.RefundId, r.CallerKey, r.Amount, r.Status, r.PayPalFee, r.NetAmount)).ToList()
            }
        };
    }
}

public class OrderView
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "";
    public List<OrderItemView> Items { get; set; } = new();
    public PaymentView Payment { get; set; } = new();
}
public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record RefundView(string? RefundId, string IdempotencyKey, decimal Amount, string Status, decimal? PayPalFee, decimal? NetAmount);
public class PaymentView
{
    public string State { get; set; } = "";
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? LastError { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public List<RefundView> Refunds { get; set; } = new();
}
