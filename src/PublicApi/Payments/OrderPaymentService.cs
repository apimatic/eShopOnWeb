using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Orders;
using PayPalServerSdk.Requests.Payments;
using Order = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order;
using Address = Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);
public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PayInput(int? PaymentMethodId, CardInput? Card);
public record RefundInput(string? IdempotencyKey, decimal? Amount, string? Note);

public class OrderPaymentService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly SavedCardService _cards;
    private readonly ILogger<OrderPaymentService> _logger;

    public OrderPaymentService(CatalogContext db, PayPalServerSdkClient paypal, PayPalSettings settings, KeyedTurns turns,
        SavedCardService cards, ILogger<OrderPaymentService> logger)
    {
        _db = db; _paypal = paypal; _settings = settings; _turns = turns; _cards = cards; _logger = logger;
    }

    private static string Fmt(decimal v) => PayPalSettings.Fmt(v);
    private PayPalServerSdk.Models.Money Money(decimal v) => new() { CurrencyCode = _settings.CurrencyCode, Value = Fmt(v) };

    // ---------- place order ----------
    public async Task<object> PlaceOrderAsync(string buyer, List<OrderLineInput>? lines, ShipToInput? ship)
    {
        if (lines is null || lines.Count == 0) throw new PaymentException(400, "At least one item is required.");
        if (lines.Any(l => l.Quantity is < 1 or > 1000)) throw new PaymentException(400, "Quantity must be between 1 and 1000.");
        if (ship is null || string.IsNullOrWhiteSpace(ship.Street) || string.IsNullOrWhiteSpace(ship.City) ||
            string.IsNullOrWhiteSpace(ship.Country) || string.IsNullOrWhiteSpace(ship.ZipCode))
            throw new PaymentException(400, "shipTo (street, city, country, zipCode) is required.");

        var wanted = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = wanted.Keys.ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync();
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0) throw new PaymentException(400, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = items.Select(i => new OrderItem(
            new CatalogItemOrdered(i.Id, i.Name, string.IsNullOrEmpty(i.PictureUri) ? "eCatalog-item-default.png" : i.PictureUri),
            i.Price, wanted[i.Id])).ToList();
        var order = new Order(buyer, new Address(ship.Street!, ship.City!, ship.State ?? "", ship.Country!, ship.ZipCode!), orderItems);
        var total = decimal.Round(order.Total(), 2);
        if (total <= 0) throw new PaymentException(400, "Order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        _db.OrderPayments.Add(NewPayment(order, total));
        await _db.SaveChangesAsync();
        return new { orderId = order.Id, state = PaymentStates.AwaitingPayment, total, currency = _settings.CurrencyCode };
    }

    private OrderPayment NewPayment(Order order, decimal total) => new()
    {
        OrderId = order.Id, BuyerId = order.BuyerId, InvoiceBase = $"eshop-{order.Id}-{Guid.NewGuid():N}"[..22], Total = total, Currency = _settings.CurrencyCode, State = PaymentStates.AwaitingPayment,
    };

    private async Task<(Order order, OrderPayment pay)> LoadAsync(int orderId, string? buyer)
    {
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId && (buyer == null || o.BuyerId == buyer))
            ?? throw new PaymentException(404, "Order not found.");
        var pay = await _db.OrderPayments.FirstOrDefaultAsync(p => p.OrderId == orderId);
        if (pay is null)
        {
            pay = NewPayment(order, decimal.Round(order.Total(), 2));
            _db.OrderPayments.Add(pay);
            await _db.SaveChangesAsync();
        }
        return (order, pay);
    }

    // ---------- views ----------
    public async Task<List<object>> MyOrdersAsync(string buyer)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyer).OrderBy(o => o.Id).ToListAsync();
        var ids = orders.Select(o => o.Id).ToList();
        var pays = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId);
        var refunds = await _db.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync();
        return orders.Select(o => (object)new
        {
            orderId = o.Id,
            orderDate = o.OrderDate,
            total = o.Total(),
            items = o.OrderItems.Select(i => new { catalogItemId = i.ItemOrdered.CatalogItemId, name = i.ItemOrdered.ProductName, unitPrice = i.UnitPrice, units = i.Units }),
            payment = pays.TryGetValue(o.Id, out var p) ? View(p, refunds.Where(r => r.OrderId == o.Id)) : null,
        }).ToList();
    }

    private static object View(OrderPayment p, IEnumerable<PaymentRefund> refunds) => new
    {
        orderId = p.OrderId,
        state = p.State,
        fulfilled = p.Fulfilled,
        total = p.Total,
        currency = p.Currency,
        failureReason = p.FailureReason,
        card = p.CardLast4 is null ? null : new { brand = p.CardBrand, last4 = p.CardLast4 },
        payPalOrderId = p.PayPalOrderId,
        authorization = p.AuthorizationId is null ? null : new { id = p.AuthorizationId, status = p.AuthorizationStatus, expiresAt = p.AuthorizationExpiresAt, reauthorizations = p.ReauthCount },
        capture = p.CaptureId is null ? null : new { id = p.CaptureId, status = p.CaptureStatus, capturedAmount = p.CapturedAmount, payPalFee = p.PayPalFee, netAmount = p.NetAmount, capturedAt = p.CapturedAt },
        refundedTotal = p.RefundedTotal,
        refunds = refunds.OrderBy(r => r.Id).Select(r => new { refundId = r.RefundId, status = r.Status, amount = r.Amount }).ToList(),
    };

    private async Task<object> ViewAsync(OrderPayment p) =>
        View(p, await _db.PaymentRefunds.AsNoTracking().Where(r => r.OrderId == p.OrderId).ToListAsync());

    private static bool IsAuthorizedOrLater(string s) =>
        s is PaymentStates.Authorized or PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded;

    // ---------- pay (authorize) ----------
    public Task<object> PayAsync(string buyer, int orderId, PayInput input)
    {
        var useCard = input.Card is not null;
        var useSaved = input.PaymentMethodId is not null;
        if (useCard == useSaved) throw new PaymentException(400, "Provide either card details or a paymentMethodId, not both or neither.");
        if (useCard) SavedCardService.ValidateCard(input.Card);

        return _turns.RunAsync($"order-{orderId}", async () =>
        {
            var (order, pay) = await LoadAsync(orderId, buyer);
            if (IsAuthorizedOrLater(pay.State)) return await ViewAsync(pay);       // a repeat: already authorized, same success
            if (pay.State is PaymentStates.Voided or PaymentStates.AuthorizationUnrenewable)
                throw new PaymentException(409, "This order was cancelled and can no longer be paid.");

            string? vaultId = null;
            if (useSaved)
                vaultId = (await _cards.GetOwnedAsync(buyer, input.PaymentMethodId!.Value)).PayPalTokenId;

            var total = pay.Total;
            var attempt = pay.AuthAttempt;
            var created = await PayPalCall.RunAsync(_logger, "CreateOrder", true, ct => _paypal.Orders.CreateOrder(new CreateOrderRequest
            {
                PayPalRequestId = $"{pay.InvoiceBase}-c{attempt}",
                Prefer = "return=representation",
                Body = new OrderRequest
                {
                    Intent = CheckoutPaymentIntent.Authorize,
                    PurchaseUnits =
                    [
                        new PurchaseUnitRequest
                        {
                            Amount = new AmountWithBreakdown { CurrencyCode = _settings.CurrencyCode, Value = Fmt(total) },
                            InvoiceId = $"{pay.InvoiceBase}-{attempt}",
                            CustomId = pay.InvoiceBase,
                        },
                    ],
                },
            }, cancellationToken: ct));
            pay.PayPalOrderId = created.Id;
            await _db.SaveChangesAsync();

            OrderAuthorizeResponse authorized;
            try
            {
                authorized = await PayPalCall.RunAsync(_logger, "AuthorizeOrder", true, ct => _paypal.Orders.AuthorizeOrder(new AuthorizeOrderRequest
                {
                    Id = created.Id!,
                    PayPalRequestId = $"{pay.InvoiceBase}-a{attempt}",
                    Prefer = "return=representation",
                    Body = new OrderAuthorizeRequest
                    {
                        PaymentSource = new OrderAuthorizeRequestPaymentSource
                        {
                            Card = vaultId is not null
                                ? new CardRequest { VaultId = vaultId }
                                : new CardRequest
                                {
                                    Number = SavedCardService.Normalize(input.Card!.Number!),
                                    Expiry = input.Card.Expiry,
                                    SecurityCode = string.IsNullOrEmpty(input.Card.SecurityCode) ? null : input.Card.SecurityCode,
                                    Name = string.IsNullOrWhiteSpace(input.Card.Name) ? null : input.Card.Name,
                                },
                        },
                    },
                }, cancellationToken: ct));
            }
            catch (PaymentException ex) when (ex.StatusCode == 422)
            {
                // a definitive decline: this attempt is dead, the next gets fresh request ids
                pay.State = PaymentStates.Failed;
                pay.FailureReason = Truncate(ex.Message);
                pay.AuthAttempt++;
                await _db.SaveChangesAsync();
                throw new PaymentException(402, ex.Message, ex.Code, ex);
            }

            if (authorized.Status is { } os && os == OrderStatus.PayerActionRequired)
            {
                await FailAsync(pay, "PayPal requires the shopper to approve in a browser (PAYER_ACTION_REQUIRED).");
                throw new PaymentException(422, "PayPal requires the shopper to approve this payment in a browser (PAYER_ACTION_REQUIRED); this API does not support an approval round-trip.", "PAYER_ACTION_REQUIRED");
            }

            var auth = authorized.PurchaseUnits?.FirstOrDefault()?.Payments?.Authorizations?.FirstOrDefault();
            if (auth?.Id is null)
            {
                await FailAsync(pay, $"No authorization returned (order status {authorized.Status}).");
                throw new PaymentException(402, $"The payment was not authorized (status {authorized.Status}).", "NOT_AUTHORIZED");
            }
            if (auth.Status is { } ast && ast == AuthorizationStatus.Denied)
            {
                await FailAsync(pay, "Authorization denied.");
                throw new PaymentException(402, "The payment was denied.", "DENIED");
            }
            if (auth.Amount is null || PayPalSettings.Parse(auth.Amount.Value) != total || auth.Amount.CurrencyCode != _settings.CurrencyCode)
            {
                _logger.LogError("Authorized amount {Amount} differs from order total {Total}; voiding", auth.Amount?.Value, total);
                await TryVoidAsync(orderId, auth.Id);
                await FailAsync(pay, "Authorized amount did not match the order total.");
                throw new PaymentException(502, "The authorized amount did not match the order total; the hold was released.", "AMOUNT_MISMATCH");
            }

            pay.State = PaymentStates.Authorized;
            pay.AuthorizationId = auth.Id;
            pay.AuthorizationStatus = auth.Status?.ToString();
            pay.AuthorizationExpiresAt = auth.ExpirationTime;
            pay.AuthorizedAt = DateTimeOffset.UtcNow;
            pay.FailureReason = null;
            var card = authorized.PaymentSource?.Card;
            pay.CardBrand = card?.Brand?.ToString();
            pay.CardLast4 = card?.LastDigits;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} authorized: {AuthorizationId} {Status}", orderId, auth.Id, auth.Status);
            return await ViewAsync(pay);
        });
    }

    private async Task FailAsync(OrderPayment pay, string reason)
    {
        pay.State = PaymentStates.Failed;
        pay.FailureReason = Truncate(reason);
        pay.AuthAttempt++;
        await _db.SaveChangesAsync();
    }

    private static string Truncate(string s) => s.Length > 480 ? s[..480] : s;

    private async Task TryVoidAsync(int orderId, string authorizationId)
    {
        try
        {
            await PayPalCall.RunAsync(_logger, "VoidPayment", true, ct => _paypal.Payments.VoidPayment(new VoidPaymentRequest
            {
                AuthorizationId = authorizationId, PayPalRequestId = $"eshop-o{orderId}-void-{authorizationId}", Prefer = "return=representation",
            }, cancellationToken: ct));
        }
        catch (PaymentException ex) { _logger.LogError(ex, "Void of {AuthorizationId} failed", authorizationId); }
    }

    // ---------- fulfil (capture) ----------
    public Task<object> FulfilAsync(int orderId) => _turns.RunAsync($"order-{orderId}", async () =>
    {
        var (_, pay) = await LoadAsync(orderId, null);
        if (pay.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded) return await ViewAsync(pay);
        if (pay.State != PaymentStates.Authorized || pay.AuthorizationId is null)
            throw new PaymentException(409, $"Order {orderId} cannot be fulfilled in state {pay.State}; it must be paid (authorized) first.", "INVALID_STATE");

        // refresh what PayPal holds for the authorization
        var current = await PayPalCall.RunAsync(_logger, "GetAuthorizedPayment", false, ct =>
            _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = pay.AuthorizationId }, cancellationToken: ct));
        pay.AuthorizationStatus = current.Status?.ToString();
        pay.AuthorizationExpiresAt = current.ExpirationTime ?? pay.AuthorizationExpiresAt;

        var status = current.Status;
        if (status is { } s0 && (s0 == AuthorizationStatus.Captured || s0 == AuthorizationStatus.PartiallyCaptured))
        {
            await RecoverCaptureAsync(pay);       // an earlier fulfil captured but died before saving
            return await ViewAsync(pay);
        }
        if (status is { } s1 && (s1 == AuthorizationStatus.Voided || s1 == AuthorizationStatus.Denied))
            await UnrenewableAsync(pay, $"PayPal reports the authorization as {s1}");

        if (DateTimeOffset.TryParse(pay.AuthorizationExpiresAt, out var exp) && exp <= DateTimeOffset.UtcNow)
            await ReauthorizeAsync(pay, "the authorization has expired");

        CapturedPayment captured;
        try
        {
            captured = await CaptureAsync(pay);
        }
        catch (PaymentException ex) when (ex.StatusCode is 422 or 409 && LooksExpired(ex))
        {
            await ReauthorizeAsync(pay, "PayPal refused the capture as expired");
            captured = await CaptureAsync(pay);
        }

        await ApplyCaptureAsync(pay, captured);
        return await ViewAsync(pay);
    });

    private static bool LooksExpired(PaymentException ex) =>
        (ex.Code ?? "").Contains("EXPIRED", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("expire", StringComparison.OrdinalIgnoreCase);

    private Task<CapturedPayment> CaptureAsync(OrderPayment pay) =>
        PayPalCall.RunAsync(_logger, "CaptureAuthorizedPayment", true, ct => _paypal.Payments.CaptureAuthorizedPayment(new CaptureAuthorizedPaymentRequest
        {
            AuthorizationId = pay.AuthorizationId!,
            PayPalRequestId = $"eshop-o{pay.OrderId}-cap-{pay.AuthorizationId}",
            Prefer = "return=representation",
            Body = new CaptureRequest { Amount = Money(pay.Total), FinalCapture = true, },
        }, cancellationToken: ct));

    private async Task ApplyCaptureAsync(OrderPayment pay, CapturedPayment captured)
    {
        if (captured.Id is null) throw new PaymentException(502, "PayPal returned no capture id.");
        var breakdown = captured.SellerReceivableBreakdown;
        if (breakdown?.PaypalFee is null || breakdown.NetAmount is null)
        {
            // pending / minimal response: ask PayPal for the capture as it stands now
            var captureId = captured.Id;
            captured = await PayPalCall.RunAsync(_logger, "GetCapturedPayment", false, ct =>
                _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = captureId }, cancellationToken: ct));
            breakdown = captured.SellerReceivableBreakdown;
        }
        pay.CaptureId = captured.Id;
        pay.CaptureStatus = captured.Status?.ToString();
        pay.CapturedAmount = captured.Amount is null ? pay.Total : PayPalSettings.Parse(captured.Amount.Value);
        pay.PayPalFee = breakdown?.PaypalFee is null ? null : PayPalSettings.Parse(breakdown.PaypalFee.Value);
        pay.NetAmount = breakdown?.NetAmount is null ? null : PayPalSettings.Parse(breakdown.NetAmount.Value);
        pay.CapturedAt ??= DateTimeOffset.UtcNow;
        pay.AuthorizationStatus = "CAPTURED";
        pay.Fulfilled = true;
        pay.State = PaymentStates.Captured;
        await _db.SaveChangesAsync();
        _logger.LogInformation("Order {OrderId} captured {CaptureId} {Status} fee={Fee} net={Net}", pay.OrderId, pay.CaptureId, pay.CaptureStatus, pay.PayPalFee, pay.NetAmount);
    }

    private async Task RecoverCaptureAsync(OrderPayment pay)
    {
        var order = await PayPalCall.RunAsync(_logger, "GetOrder", false, ct =>
            _paypal.Orders.GetOrder(new GetOrderRequest { Id = pay.PayPalOrderId! }, cancellationToken: ct));
        var cap = order.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        if (cap?.Id is null) throw new PaymentException(502, "The authorization is captured at PayPal but the capture could not be located.");
        var capId = cap.Id;
        var full = await PayPalCall.RunAsync(_logger, "GetCapturedPayment", false, ct =>
            _paypal.Payments.GetCapturedPayment(new GetCapturedPaymentRequest { CaptureId = capId }, cancellationToken: ct));
        await ApplyCaptureAsync(pay, full);
    }

    private async Task ReauthorizeAsync(OrderPayment pay, string why)
    {
        try
        {
            var re = await PayPalCall.RunAsync(_logger, "ReauthorizePayment", true, ct => _paypal.Payments.ReauthorizePayment(new ReauthorizePaymentRequest
            {
                AuthorizationId = pay.AuthorizationId!,
                PayPalRequestId = $"{pay.InvoiceBase}-ra{pay.ReauthCount + 1}",
                Prefer = "return=representation",
                Body = new ReauthorizeRequest { Amount = Money(pay.Total) },
            }, cancellationToken: ct));
            if (re.Id is { Length: > 0 }) pay.AuthorizationId = re.Id;
            pay.AuthorizationExpiresAt = re.ExpirationTime ?? pay.AuthorizationExpiresAt;
            pay.AuthorizationStatus = re.Status?.ToString();
            pay.ReauthCount++;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} authorization renewed ({Why}): {AuthorizationId}", pay.OrderId, why, pay.AuthorizationId);
        }
        catch (PaymentException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            await UnrenewableAsync(pay, $"{why}; PayPal refused to renew it: {ex.Message}");
        }
    }

    private async Task UnrenewableAsync(OrderPayment pay, string reason)
    {
        pay.State = PaymentStates.AuthorizationUnrenewable;
        pay.FailureReason = Truncate(reason);
        await _db.SaveChangesAsync();
        throw new PaymentException(409,
            $"Order {pay.OrderId} cannot be fulfilled: the payment authorization {pay.AuthorizationId} (placed {pay.AuthorizedAt:u}) is stale and can no longer be renewed ({reason}). " +
            $"No money was taken. Cancel the order (POST /api/orders/{pay.OrderId}/cancel) and ask the shopper to place and pay for a new order.",
            "AUTHORIZATION_UNRENEWABLE");
    }

    // ---------- cancel (void) ----------
    public Task<object> CancelAsync(int orderId) => _turns.RunAsync($"order-{orderId}", async () =>
    {
        var (_, pay) = await LoadAsync(orderId, null);
        if (pay.State == PaymentStates.Voided) return await ViewAsync(pay);
        if (pay.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
            throw new PaymentException(409, "The order was already fulfilled; use a refund instead.", "INVALID_STATE");

        if (pay.AuthorizationId is not null && (pay.State is PaymentStates.Authorized or PaymentStates.AuthorizationUnrenewable))
        {
            try
            {
                await PayPalCall.RunAsync(_logger, "VoidPayment", true, ct => _paypal.Payments.VoidPayment(new VoidPaymentRequest
                {
                    AuthorizationId = pay.AuthorizationId, PayPalRequestId = $"eshop-o{orderId}-void-{pay.AuthorizationId}", Prefer = "return=representation",
                }, cancellationToken: ct));
            }
            catch (PaymentException ex) when (ex.StatusCode is 409 or 422 or 404)
            {
                // already voided / expired at PayPal? read the truth rather than guessing
                var cur = await PayPalCall.RunAsync(_logger, "GetAuthorizedPayment", false, ct =>
                    _paypal.Payments.GetAuthorizedPayment(new GetAuthorizedPaymentRequest { AuthorizationId = pay.AuthorizationId }, cancellationToken: ct));
                if (cur.Status is { } cs && (cs == AuthorizationStatus.Captured || cs == AuthorizationStatus.PartiallyCaptured))
                    throw new PaymentException(409, "The authorization was already captured; use a refund instead.", "INVALID_STATE");
                var isVoided = cur.Status is { } vs && vs == AuthorizationStatus.Voided;
                if (!isVoided && pay.State != PaymentStates.AuthorizationUnrenewable) throw;
            }
            pay.AuthorizationStatus = "VOIDED";
        }
        pay.State = PaymentStates.Voided;
        await _db.SaveChangesAsync();
        return await ViewAsync(pay);
    });

    // ---------- refunds ----------
    public Task<object> RefundAsync(string buyer, int orderId, RefundInput input)
    {
        if (string.IsNullOrWhiteSpace(input.IdempotencyKey) || input.IdempotencyKey.Length > 200)
            throw new PaymentException(400, "An idempotencyKey (body field or Idempotency-Key header, up to 200 characters) is required.");
        if (input.Amount is { } a && (a <= 0 || decimal.Round(a, 2) != a)) throw new PaymentException(400, "Refund amount must be positive with at most 2 decimals.");

        return _turns.RunAsync($"order-{orderId}", async () =>
        {
            var (_, pay) = await LoadAsync(orderId, buyer);
            var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.IdempotencyKey!))).ToLowerInvariant();
            var prior = await _db.PaymentRefunds.FirstOrDefaultAsync(r => r.OrderId == orderId && r.KeyHash == keyHash);
            if (prior is not null)
            {
                if (input.Amount is { } pa && pa != prior.Amount)
                    throw new PaymentException(409, "This idempotency key was already used for a refund of a different amount.", "IDEMPOTENCY_KEY_REUSED");
                return RefundResult(prior, pay);            // a repeat: the same refund, the same success
            }

            if (pay.State is not (PaymentStates.Captured or PaymentStates.PartiallyRefunded) || pay.CaptureId is null)
                throw new PaymentException(409, $"Order {orderId} has no refundable captured payment (state {pay.State}).", "INVALID_STATE");

            var captured = pay.CapturedAmount ?? pay.Total;
            var remaining = captured - pay.RefundedTotal;
            var amount = input.Amount ?? remaining;
            if (amount <= 0 || amount > remaining)
                throw new PaymentException(422, $"Refund of {Fmt(amount)} exceeds the refundable balance {Fmt(remaining)} {pay.Currency}.", "REFUND_EXCEEDS_CAPTURE");

            var requestId = $"{pay.InvoiceBase}-r-{keyHash}";
            var refund = await PayPalCall.RunAsync(_logger, "RefundCapturedPayment", true, ct => _paypal.Payments.RefundCapturedPayment(new RefundCapturedPaymentRequest
            {
                CaptureId = pay.CaptureId,
                PayPalRequestId = requestId,
                Prefer = "return=representation",
                Body = new RefundRequest
                {
                    Amount = Money(amount),
                    NoteToPayer = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note,
                },
            }, cancellationToken: ct));
            if (refund.Id is null) throw new PaymentException(502, "PayPal returned no refund id.");

            var row = new PaymentRefund
            {
                OrderId = orderId, KeyHash = keyHash, PayPalRequestId = requestId, RefundId = refund.Id,
                Status = refund.Status?.ToString() ?? "UNKNOWN", Amount = amount, Currency = pay.Currency,
            };
            _db.PaymentRefunds.Add(row);
            var failed = refund.Status is { } rs && (rs == RefundStatus.Failed || rs == RefundStatus.Cancelled);
            if (!failed) pay.RefundedTotal += amount;
            pay.State = pay.RefundedTotal >= captured ? PaymentStates.Refunded : pay.RefundedTotal > 0 ? PaymentStates.PartiallyRefunded : pay.State;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Order {OrderId} refund {RefundId} {Status} {Amount}", orderId, row.RefundId, row.Status, amount);
            return RefundResult(row, pay);
        });
    }

    private static object RefundResult(PaymentRefund r, OrderPayment p) => new
    {
        refundId = r.RefundId, status = r.Status, amount = r.Amount, currency = r.Currency,
        orderId = p.OrderId, orderState = p.State, refundedTotal = p.RefundedTotal,
    };
}
