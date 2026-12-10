using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Order payment lifecycle: place, authorize (pay), capture (fulfil), void (cancel), refund, report.
/// Every PayPal write follows claim -> PayPal call -> record result. The claim is a primary-key insert into the
/// app's own database, so a second concurrent caller is refused by the store before it reaches PayPal.
/// </summary>
public class PaymentService
{
    // PayPal honours an authorization for 3 days; renewal is possible from day 4 until day 29 (Payments.ReauthorizePayment remarks).
    private static readonly TimeSpan HonorPeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaxReauthAge = TimeSpan.FromDays(29);
    // A claim that never finished (crashed process) becomes resumable after this long.
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReportingLag = TimeSpan.FromHours(3);

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly SavedCardService _cards;
    private readonly PayPalSettings _settings;
    private readonly IUriComposer _uriComposer;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(CatalogContext db, IPayPalGateway paypal, SavedCardService cards, PayPalSettings settings,
        IUriComposer uriComposer, ILogger<PaymentService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _paypal = paypal;
        _cards = cards;
        _settings = settings;
        _uriComposer = uriComposer;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    // ---- place order ------------------------------------------------------------------------------------------

    public async Task<PlaceOrderResult> PlaceOrderAsync(string buyerId, PlaceOrderInput input, CancellationToken ct)
    {
        var addr = input.ShipToAddress;
        if (addr is null || string.IsNullOrWhiteSpace(addr.Street) || string.IsNullOrWhiteSpace(addr.City)
            || string.IsNullOrWhiteSpace(addr.Country) || string.IsNullOrWhiteSpace(addr.ZipCode))
            throw new PaymentException(400, "shipToAddress requires street, city, country and zipCode.");
        if (input.Items is null || input.Items.Count == 0)
            throw new PaymentException(400, "items must contain at least one catalog item.");
        if (input.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "Each item quantity must be between 1 and 1000.");

        var wanted = input.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(422, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        // Prices always come from the catalog, never from the caller.
        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri)), c.Price, wanted[c.Id])).ToList();
        var order = new Order(buyerId, new Address(addr.Street!, addr.City!, addr.State ?? string.Empty, addr.Country!, addr.ZipCode!), items);
        var total = Math.Round(order.Total(), 2, MidpointRounding.AwayFromZero);
        if (total <= 0)
            throw new PaymentException(422, "The order total must be greater than zero.");

        var payment = new OrderPayment
        {
            Order = order,
            BuyerId = buyerId,
            Amount = total,
            Currency = _settings.CurrencyCode,
            State = PaymentStates.AwaitingPayment,
        };
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return new PlaceOrderResult(order.Id, total, payment.Currency, payment.State);
    }

    // ---- pay (authorize) --------------------------------------------------------------------------------------

    public async Task<PaymentView> PayAsync(string buyerId, int orderId, PayInput input, CancellationToken ct)
    {
        var p = await LoadOwnedAsync(orderId, buyerId, ct);
        if (p.State != PaymentStates.AwaitingPayment)
        {
            if (p.State is PaymentStates.Authorized or PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
                return await ViewAsync(p, ct);   // double click: already paid, never authorize twice
            throw new PaymentException(409, $"Order {orderId} is {p.State} and can no longer be paid.");
        }

        var hasCard = input.Card is not null;
        var hasSaved = !string.IsNullOrWhiteSpace(input.PaymentMethodId);
        if (hasCard == hasSaved)
            throw new PaymentException(400, "Provide exactly one of 'card' or 'paymentMethodId'.");
        if (input.Amount is not null && Math.Round(input.Amount.Value, 2) != p.Amount)
            throw new PaymentException(422, $"The order total is {p.Amount:F2} {p.Currency}; the amount sent does not match.");

        CardInput? card = null;
        string? vaultId = null;
        if (hasCard)
            card = CardValidator.Normalize(input.Card!);
        else
            vaultId = await _cards.RequireUsableAsync(buyerId, input.PaymentMethodId!.Trim(), ct);

        // 1. claim
        var claim = await TryClaimAsync(orderId, PaymentClaim.Authorize, $"au-{orderId}-{p.RequestNonce}-{p.AuthAttempt}", ct);
        if (claim is null)
        {
            p = await LoadOwnedAsync(orderId, buyerId, ct);
            return await ViewAsync(p, ct);   // someone else completed it meanwhile
        }

        p = await LoadOwnedAsync(orderId, buyerId, ct);
        if (p.State != PaymentStates.AwaitingPayment)
        {
            await CompleteClaimAsync(claim, ct);
            return await ViewAsync(p, ct);
        }

        // 2. PayPal calls (deterministic request ids make a replay return the original result)
        var attempt = p.AuthAttempt;
        try
        {
            if (p.PayPalOrderId is null)
            {
                p.PayPalOrderId = await _paypal.CreateOrderAsync($"co-{orderId}-{p.RequestNonce}-{attempt}", $"ESHOP-{orderId}-{attempt}-{p.RequestNonce}", orderId.ToString(), p.Amount, ct);
                await _db.SaveChangesAsync(ct);
            }

            var r = await _paypal.AuthorizeAsync($"au-{orderId}-{p.RequestNonce}-{attempt}", p.PayPalOrderId, card, vaultId, ct);
            if (r.PayerActionRequired)
                throw new PayPalException("PayPal requires the shopper to approve this payment in a browser (payer action / 3-D Secure). This API does not support that round-trip.", 422, false, "PAYER_ACTION_REQUIRED");
            if (r.AuthorizationId is null || r.AuthorizationStatus is not ("CREATED" or "PENDING"))
                throw new PayPalException($"PayPal did not authorize the payment (status {r.OrderStatus ?? "unknown"}/{r.AuthorizationStatus ?? "none"}).", 422, false);
            if (r.Amount is not null && r.Amount != p.Amount)
                throw new PayPalException($"PayPal authorized {r.Amount:F2} but the order total is {p.Amount:F2}.", 502, false);

            // 3. record
            p.State = PaymentStates.Authorized;
            p.AuthorizationId = r.AuthorizationId;
            p.AuthorizationStatus = r.AuthorizationStatus;
            p.AuthorizedAt = r.CreatedAt ?? _clock.GetUtcNow();
            p.AuthorizationExpiresAt = r.ExpiresAt;
            p.CardBrand = r.CardBrand ?? p.CardBrand;
            p.CardLast4 = r.CardLast4 ?? (card?.Number is { Length: >= 4 } n ? n[^4..] : p.CardLast4);
            claim.Outcome = "Done";
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} authorized: PayPal order {PayPalOrderId}, authorization {AuthorizationId}", orderId, p.PayPalOrderId, p.AuthorizationId);
            return await ViewAsync(p, ct);
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown || ex.ServerError)
        {
            // Definitive refusal: release the claim and use fresh PayPal request ids next time.
            p.AuthAttempt++;
            p.PayPalOrderId = null;
            _db.PaymentClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw Map(ex);
        }
        catch (PayPalException ex)
        {
            await MarkUnknownAsync(claim);
            throw Map(ex);
        }
    }

    // ---- fulfil (capture) -------------------------------------------------------------------------------------

    public async Task<PaymentView> FulfilAsync(int orderId, CancellationToken ct)
    {
        var p = await LoadAsync(orderId, ct);
        if (p.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
            return await ViewAsync(p, ct);   // already fulfilled: idempotent
        if (p.State is not (PaymentStates.Authorized or PaymentStates.NeedsOperator))
            throw new PaymentException(409, $"Order {orderId} is {p.State}; only an authorized order can be fulfilled.");

        var claim = await TryClaimAsync(orderId, PaymentClaim.Settle, $"cap-{orderId}-{p.RequestNonce}-{p.KeyEpoch}", ct);
        if (claim is null)
            return await ViewAsync(await LoadAsync(orderId, ct), ct);
        p = await LoadAsync(orderId, ct);
        if (p.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
        {
            await CompleteClaimAsync(claim, ct);
            return await ViewAsync(p, ct);
        }
        if (p.State is not (PaymentStates.Authorized or PaymentStates.NeedsOperator))
            throw new PaymentException(409, $"Order {orderId} is {p.State}; only an authorized order can be fulfilled.");

        try
        {
            var now = _clock.GetUtcNow();
            var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);
            p.AuthorizationStatus = auth.Status ?? p.AuthorizationStatus;

            if (auth.Status is "CAPTURED" or "PARTIALLY_CAPTURED")
            {
                // An earlier capture attempt landed but was never recorded: recover it instead of capturing again.
                var snapshot = await _paypal.GetOrderPaymentsAsync(p.PayPalOrderId!, ct);
                var existing = snapshot.Captures.FirstOrDefault();
                if (existing?.Id is null)
                    throw new PayPalException("The authorization is captured at PayPal but the capture could not be found.", 502, true);
                await RecordCaptureAsync(p, existing, ct);
                claim.Outcome = "Done";
                await _db.SaveChangesAsync(ct);
                return await ViewAsync(p, ct);
            }
            if (auth.Status is "VOIDED" or "DENIED" or "EXPIRED")
                throw NeedsOperator(p, $"PayPal reports the authorization as {auth.Status}.");

            var age = now - (p.AuthorizedAt ?? auth.CreatedAt ?? now);
            string? renewNote = null;
            if (age > HonorPeriod || (p.AuthorizationExpiresAt is { } exp && exp <= now))
            {
                if (age >= MaxReauthAge + TimeSpan.FromDays(1))
                {
                    renewNote = "it is older than PayPal's 29-day renewal limit";
                }
                else
                {
                    try
                    {
                        var renewed = await _paypal.ReauthorizeAsync($"reauth-{orderId}-{p.RequestNonce}-{p.KeyEpoch}-{p.ReauthCount + 1}", p.AuthorizationId!, p.Amount, ct);
                        p.ReauthCount++;
                        if (renewed.Id is not null) p.AuthorizationId = renewed.Id;
                        p.AuthorizationStatus = renewed.Status ?? p.AuthorizationStatus;
                        p.AuthorizedAt = renewed.CreatedAt ?? now;
                        p.AuthorizationExpiresAt = renewed.ExpiresAt ?? p.AuthorizationExpiresAt;
                        await _db.SaveChangesAsync(ct);
                        _logger.LogInformation("Order {OrderId}: authorization renewed to {AuthorizationId}", orderId, p.AuthorizationId);
                    }
                    catch (PayPalException ex) when (!ex.OutcomeUnknown)
                    {
                        renewNote = $"PayPal refused to renew it ({ex.Message})";
                    }
                }
            }

            CaptureInfo capture;
            try
            {
                capture = await _paypal.CaptureAsync($"cap-{orderId}-{p.RequestNonce}-{p.KeyEpoch}", p.AuthorizationId!, p.Amount, ct);
            }
            catch (PayPalException ex) when (!ex.OutcomeUnknown && (renewNote is not null || age > HonorPeriod))
            {
                throw NeedsOperator(p, $"{(renewNote is null ? "" : "It " + renewNote + "; ")}capture was also refused ({ex.Message})");
            }

            if (capture.Id is null || capture.Status is "DECLINED" or "FAILED")
                throw new PayPalException($"PayPal did not capture the payment (status {capture.Status ?? "unknown"}).", 422, false);
            if (capture.Fee is null || capture.Net is null)
                capture = await _paypal.GetCaptureAsync(capture.Id, ct);

            await RecordCaptureAsync(p, capture, ct);
            claim.Outcome = "Done";
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} captured: capture {CaptureId}, fee {Fee}, net {Net}", orderId, p.CaptureId, p.PayPalFee, p.NetAmount);
            return await ViewAsync(p, ct);
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown || ex.ServerError)
        {
            if (ex.ServerError)
            {
                p.KeyEpoch++;   // PayPal may have cached its 5xx against the request id
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            await ReleaseClaimAsync(claim);
            throw Map(ex);
        }
        catch (PayPalException ex)
        {
            await MarkUnknownAsync(claim);
            throw Map(ex);
        }
    }

    private PaymentException NeedsOperator(OrderPayment p, string reason)
    {
        p.State = PaymentStates.NeedsOperator;
        p.OperatorNote = $"Authorization {p.AuthorizationId} (created {p.AuthorizedAt:yyyy-MM-dd}) cannot be captured or renewed: {reason} " +
                         $"Action: cancel order {p.OrderId} (POST /api/orders/{p.OrderId}/cancel) to release the hold and ask the shopper to place and pay a new order.";
        _db.SaveChanges();
        return new PaymentException(409, p.OperatorNote);
    }

    private Task RecordCaptureAsync(OrderPayment p, CaptureInfo capture, CancellationToken ct)
    {
        p.State = PaymentStates.Captured;
        p.CaptureId = capture.Id;
        p.CaptureStatus = capture.Status;
        p.CapturedAmount = capture.Amount ?? p.Amount;
        p.PayPalFee = capture.Fee;
        p.NetAmount = capture.Net;
        p.CapturedAt = _clock.GetUtcNow();
        p.AuthorizationStatus = "CAPTURED";
        p.OperatorNote = null;
        return _db.SaveChangesAsync(ct);
    }

    // ---- cancel (void) ----------------------------------------------------------------------------------------

    public async Task<PaymentView> CancelAsync(int orderId, CancellationToken ct)
    {
        var p = await LoadAsync(orderId, ct);
        if (p.State == PaymentStates.Cancelled)
            return await ViewAsync(p, ct);
        if (p.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
            throw new PaymentException(409, $"Order {orderId} is already fulfilled; use POST /api/orders/{orderId}/refunds to return the money.");

        var claim = await TryClaimAsync(orderId, PaymentClaim.Settle, $"void-{orderId}-{p.RequestNonce}-{p.KeyEpoch}", ct);
        if (claim is null)
            return await ViewAsync(await LoadAsync(orderId, ct), ct);
        p = await LoadAsync(orderId, ct);
        if (p.State is PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded)
        {
            await ReleaseClaimAsync(claim);
            throw new PaymentException(409, $"Order {orderId} was fulfilled; use POST /api/orders/{orderId}/refunds to return the money.");
        }
        if (p.State == PaymentStates.Cancelled)
        {
            await CompleteClaimAsync(claim, ct);
            return await ViewAsync(p, ct);
        }

        try
        {
            if (p.State == PaymentStates.AwaitingPayment)
            {
                var payInFlight = await _db.PaymentClaims.AsNoTracking()
                    .AnyAsync(c => c.OrderId == orderId && c.Phase == PaymentClaim.Authorize && c.Outcome != "Done", ct);
                if (payInFlight)
                    throw new PaymentException(409, $"A payment for order {orderId} is in progress or its outcome is unsettled; retry the payment, then cancel.");
            }
            else
            {
                try
                {
                    var voided = await _paypal.VoidAsync($"void-{orderId}-{p.RequestNonce}-{p.KeyEpoch}", p.AuthorizationId!, ct);
                    p.VoidStatus = voided.Status ?? "VOIDED";
                }
                catch (PayPalException ex) when (!ex.OutcomeUnknown)
                {
                    var auth = await _paypal.GetAuthorizationAsync(p.AuthorizationId!, ct);   // already voided counts as success
                    if (auth.Status != "VOIDED")
                        throw;
                    p.VoidStatus = auth.Status;
                }
                p.AuthorizationStatus = "VOIDED";
            }
            p.State = PaymentStates.Cancelled;
            p.OperatorNote = null;
            claim.Outcome = "Done";
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("Order {OrderId} cancelled, authorization released", orderId);
            return await ViewAsync(p, ct);
        }
        catch (PaymentException)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
        catch (PayPalException ex) when (!ex.OutcomeUnknown || ex.ServerError)
        {
            if (ex.ServerError)
            {
                p.KeyEpoch++;   // PayPal may have cached its 5xx against the request id
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            await ReleaseClaimAsync(claim);
            throw Map(ex);
        }
        catch (PayPalException ex)
        {
            await MarkUnknownAsync(claim);
            throw Map(ex);
        }
    }

    // ---- refunds ----------------------------------------------------------------------------------------------

    public async Task<RefundResult> RefundAsync(string buyerId, int orderId, RefundInput input, CancellationToken ct)
    {
        var key = input.IdempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 128)
            throw new PaymentException(400, "idempotencyKey (or the Idempotency-Key header) is required, 1-128 characters.");
        if (input.Amount is not null && (input.Amount <= 0 || Math.Round(input.Amount.Value, 2) != input.Amount))
            throw new PaymentException(400, "amount must be positive with at most 2 decimals.");

        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..32];
        

        for (var round = 0; round < 6; round++)
        {
            _db.ChangeTracker.Clear();
            var p = await LoadOwnedAsync(orderId, buyerId, ct);
            if (p.State is not (PaymentStates.Captured or PaymentStates.PartiallyRefunded or PaymentStates.Refunded) || p.CaptureId is null || p.CapturedAmount is null)
                throw new PaymentException(409, $"Order {orderId} has no captured payment to refund (state {p.State}).");

            var rec = await _db.RefundRecords.FirstOrDefaultAsync(r => r.OrderId == orderId && r.KeyHash == keyHash, ct);
            if (rec is null)
            {
                var ledger = await _db.RefundRecords.AsNoTracking().Where(r => r.OrderId == orderId).ToListAsync(ct);
                var reserved = ledger.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);
                var remaining = p.CapturedAmount.Value - reserved;
                var amount = input.Amount ?? remaining;
                if (amount <= 0 || amount > remaining)
                    throw new PaymentException(422, $"Cannot refund {(input.Amount is null ? "anything" : amount.ToString("F2"))}: captured {p.CapturedAmount:F2}, already refunded or in flight {reserved:F2}, refundable {remaining:F2} {p.Currency}.");

                var seq = (ledger.Count == 0 ? 0 : ledger.Max(r => r.Seq)) + 1;
                rec = new RefundRecord { OrderId = orderId, KeyHash = keyHash, Seq = seq, Amount = amount, Status = "PENDING", PayPalRequestId = $"rf-{orderId}-{p.RequestNonce}-{keyHash}", CreatedAt = _clock.GetUtcNow() };
                _db.RefundRecords.Add(rec);
                _db.RefundSequences.Add(new RefundSequence { OrderId = orderId, Seq = seq });
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (IsDuplicateKey(ex))
                {
                    continue;   // same key raced us, or another refund took this ledger slot: re-read and re-check
                }
            }
            else
            {
                if (input.Amount is not null && input.Amount != rec.Amount)
                    throw new PaymentException(409, "This idempotency key was already used for a refund of a different amount.");
                if (rec.Status is "FAILED" or "CANCELLED")
                    throw new PaymentException(409, "This idempotency key was used by a refund that failed; use a new key to try again.");
                if (rec.RefundId is not null)
                    return await RefundResultAsync(p, rec, ct);   // repeated request: same refund, nothing new sent
            }

            try
            {
                var refund = await _paypal.RefundAsync(rec.PayPalRequestId, p.CaptureId, rec.Amount, ct);
                if (refund.Id is null || refund.Status is "FAILED" or "CANCELLED")
                    throw new PayPalException($"PayPal did not complete the refund (status {refund.Status ?? "unknown"}).", 422, false);
                rec.RefundId = refund.Id;
                rec.Status = refund.Status ?? "COMPLETED";
                await _db.SaveChangesAsync(ct);   // the recompute below reads the ledger from the store
                await RecomputeRefundStateAsync(p, ct);
                _logger.LogInformation("Order {OrderId}: refund {RefundId} of {Amount}", orderId, rec.RefundId, rec.Amount);
                return await RefundResultAsync(p, rec, ct);
            }
            catch (PayPalException ex) when (!ex.OutcomeUnknown)
            {
                rec.Status = "FAILED";
                await _db.SaveChangesAsync(CancellationToken.None);
                throw Map(ex);
            }
            catch (PayPalException ex)
            {
                throw Map(ex);   // record stays PENDING: repeating the same key replays the same PayPal request id
            }
        }
        throw new PaymentException(409, "Too many concurrent refunds on this order; retry.");
    }

    private async Task RecomputeRefundStateAsync(OrderPayment p, CancellationToken ct)
    {
        var done = await _db.RefundRecords.Where(r => r.OrderId == p.OrderId && r.RefundId != null && r.Status != "FAILED" && r.Status != "CANCELLED")
            .Select(r => r.Amount).ToListAsync(ct);
        p.RefundedAmount = done.Sum();
        p.State = p.RefundedAmount >= (p.CapturedAmount ?? 0) ? PaymentStates.Refunded
            : p.RefundedAmount > 0 ? PaymentStates.PartiallyRefunded : PaymentStates.Captured;
        await _db.SaveChangesAsync(ct);
    }

    private async Task<RefundResult> RefundResultAsync(OrderPayment p, RefundRecord rec, CancellationToken ct) => new()
    {
        RefundId = rec.RefundId,
        Status = rec.Status,
        Amount = rec.Amount,
        Currency = p.Currency,
        Payment = await ViewAsync(p, ct),
    };

    // ---- reads ------------------------------------------------------------------------------------------------

    public async Task<List<MyOrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.RefundRecords.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct)).ToLookup(r => r.OrderId);
        return orders.Select(o =>
        {
            var view = payments.TryGetValue(o.Id, out var p)
                ? ToView(p, refunds[o.Id])
                : new PaymentView { OrderId = o.Id, State = PaymentStates.AwaitingPayment, Amount = Math.Round(o.Total(), 2), Currency = _settings.CurrencyCode };
            return new MyOrderView
            {
                OrderId = o.Id,
                OrderDate = o.OrderDate,
                Total = Math.Round(o.Total(), 2),
                Items = o.OrderItems.Select(i => new OrderLineView { CatalogItemId = i.ItemOrdered.CatalogItemId, ProductName = i.ItemOrdered.ProductName, UnitPrice = i.UnitPrice, Units = i.Units }).ToList(),
                Payment = view,
            };
        }).ToList();
    }

    public async Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (to > now) to = now;
        if (from >= to)
            throw new PaymentException(400, "'from' must be earlier than 'to' (and not in the future).");
        if (from < now.AddYears(-3))
            throw new PaymentException(422, "PayPal transaction search only covers the last 3 years.");

        var report = new ReconciliationReport { From = from, To = to, Complete = true };
        var seen = new Dictionary<string, PayPalTransaction>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(120));

        // PayPal searches at most 31 days at a time and 500 rows per page: split the range and walk every page.
        for (var start = from; start < to; start = start.AddDays(30))
        {
            var end = start.AddDays(30) < to ? start.AddDays(30) : to;
            try
            {
                var page = 1;
                int totalPages;
                do
                {
                    var result = await _paypal.SearchTransactionsPageAsync(start, end, page, budget.Token);
                    foreach (var t in result.Items)
                        seen[t.TransactionId ?? Guid.NewGuid().ToString()] = t;
                    totalPages = result.TotalPages;
                    page++;
                    if (page > 500)
                    {
                        report.Complete = false;
                        report.Warnings.Add($"Window {start:u}..{end:u}: stopped after 500 pages.");
                        break;
                    }
                } while (page <= totalPages);
            }
            catch (PayPalException ex)
            {
                report.Complete = false;
                report.Warnings.Add($"Window {start:u}..{end:u} could not be read: {ex.Message}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                report.Complete = false;
                report.Warnings.Add("Time budget exhausted before every window was read.");
                break;
            }
        }

        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync(ct);
        var refundRecords = await _db.RefundRecords.AsNoTracking().Where(r => r.RefundId != null).ToListAsync(ct);
        var byCapture = payments.Where(p => p.CaptureId != null).ToDictionary(p => p.CaptureId!, p => p);
        var byAuth = payments.Where(p => p.AuthorizationId != null).GroupBy(p => p.AuthorizationId!).ToDictionary(g => g.Key, g => g.First());
        var byId = payments.ToDictionary(p => p.OrderId);
        var refundById = refundRecords.ToDictionary(r => r.RefundId!, r => r);
        var matchedCaptures = new HashSet<string>();
        var matchedRefunds = new HashSet<string>();
        var invoice = new Regex(@"^ESHOP-(\d+)(?:-.*)?$", RegexOptions.Compiled);

        foreach (var t in seen.Values.OrderBy(t => t.InitiatedAt))
        {
            OrderPayment? order = null;
            string? how = null;
            if (t.TransactionId is not null && byCapture.TryGetValue(t.TransactionId, out var o1)) { order = o1; how = "capture id"; matchedCaptures.Add(t.TransactionId); }
            else if (t.TransactionId is not null && refundById.TryGetValue(t.TransactionId, out var r1) && byId.TryGetValue(r1.OrderId, out var o2)) { order = o2; how = "refund id"; matchedRefunds.Add(t.TransactionId); }
            else if (t.ReferenceId is not null && byCapture.TryGetValue(t.ReferenceId, out var o3)) { order = o3; how = "capture reference"; matchedCaptures.Add(t.ReferenceId); }
            else if (t.ReferenceId is not null && byAuth.TryGetValue(t.ReferenceId, out var o4)) { order = o4; how = "authorization reference"; }
            else if (t.InvoiceId is not null && invoice.Match(t.InvoiceId) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var oid) && byId.TryGetValue(oid, out var o5)) { order = o5; how = "invoice id"; }

            var row = new ReconciliationRow
            {
                Match = order is null ? "PayPalOnly" : "Matched",
                TransactionId = t.TransactionId, EventCode = t.EventCode, Status = t.Status, Amount = t.Amount, Currency = t.Currency,
                Fee = t.Fee, InvoiceId = t.InvoiceId, Date = t.InitiatedAt, OrderId = order?.OrderId, OrderPaymentState = order?.State,
                Note = order is null ? "PayPal has this transaction; no eShop order payment matches it." : $"Matched by {how}.",
            };
            report.Rows.Add(row);
        }

        // eShop captures/refunds in range that PayPal did not report.
        foreach (var p in payments.Where(p => p.CapturedAt >= from && p.CapturedAt <= to && p.CaptureId is not null && !matchedCaptures.Contains(p.CaptureId)))
        {
            var recent = now - p.CapturedAt < ReportingLag;
            report.Rows.Add(new ReconciliationRow
            {
                Match = "EshopOnly", TransactionId = p.CaptureId, EventCode = "capture", Status = p.CaptureStatus, Amount = p.CapturedAmount, Currency = p.Currency,
                Date = p.CapturedAt, OrderId = p.OrderId, OrderPaymentState = p.State,
                Note = recent ? "eShop captured this payment but PayPal's report does not show it yet (within the ~3 h reporting lag)." : "eShop recorded this capture but PayPal's report does not list it.",
            });
        }
        foreach (var r in refundRecords.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && !matchedRefunds.Contains(r.RefundId!)))
        {
            var recent = now - r.CreatedAt < ReportingLag;
            var op = byId.GetValueOrDefault(r.OrderId);
            report.Rows.Add(new ReconciliationRow
            {
                Match = "EshopOnly", TransactionId = r.RefundId, EventCode = "refund", Status = r.Status, Amount = r.Amount, Currency = op?.Currency,
                Date = r.CreatedAt, OrderId = r.OrderId, OrderPaymentState = op?.State,
                Note = recent ? "eShop issued this refund but PayPal's report does not show it yet (within the ~3 h reporting lag)." : "eShop recorded this refund but PayPal's report does not list it.",
            });
        }

        report.PayPalTransactionCount = seen.Count;
        report.MatchedCount = report.Rows.Count(r => r.Match == "Matched");
        report.PayPalOnlyCount = report.Rows.Count(r => r.Match == "PayPalOnly");
        report.EshopOnlyCount = report.Rows.Count(r => r.Match == "EshopOnly");
        return report;
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private async Task<OrderPayment> LoadAsync(int orderId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var p = await _db.OrderPayments.FirstOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (p is not null)
            return p;
        var order = await _db.Orders.AsNoTracking().Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null)
            throw new PaymentException(404, $"Order {orderId} was not found.");
        // An order created outside this API (e.g. the storefront) has no payment row yet: create it lazily.
        p = new OrderPayment { OrderId = orderId, BuyerId = order.BuyerId, Amount = Math.Round(order.Total(), 2), Currency = _settings.CurrencyCode };
        _db.OrderPayments.Add(p);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            p = await _db.OrderPayments.FirstAsync(x => x.OrderId == orderId, ct);
        }
        return p;
    }

    /// <summary>Another shopper's order is reported as not found, never as forbidden.</summary>
    private async Task<OrderPayment> LoadOwnedAsync(int orderId, string buyerId, CancellationToken ct)
    {
        var p = await LoadAsync(orderId, ct);
        if (!string.Equals(p.BuyerId, buyerId, StringComparison.Ordinal))
            throw new PaymentException(404, $"Order {orderId} was not found.");
        return p;
    }

    /// <summary>
    /// Inserts the claim row (primary key OrderId+Phase). Returns the claim to proceed with, or null when another
    /// caller already completed the work. Throws 409 while another caller is mid-flight.
    /// </summary>
    private async Task<PaymentClaim?> TryClaimAsync(int orderId, string phase, string requestId, CancellationToken ct)
    {
        var claim = new PaymentClaim { OrderId = orderId, Phase = phase, ClaimedAt = _clock.GetUtcNow(), Outcome = "Pending", PayPalRequestId = requestId };
        _db.PaymentClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.PaymentClaims.FirstOrDefaultAsync(c => c.OrderId == orderId && c.Phase == phase, ct);
            if (existing is null)
                throw new PaymentException(409, "A concurrent request is handling this order; retry shortly.");
            if (existing.Outcome == "Done")
                return null;
            var stale = _clock.GetUtcNow() - existing.ClaimedAt > ClaimLease;
            if (existing.Outcome == "Unknown" || stale)
            {
                // The earlier attempt's outcome was never settled: take it over and re-send with the same PayPal request ids.
                existing.Outcome = "Pending";
                existing.ClaimedAt = _clock.GetUtcNow();
                existing.PayPalRequestId = requestId;
                await _db.SaveChangesAsync(ct);
                return existing;
            }
            throw new PaymentException(409, "This operation is already in progress for the order; it was not sent twice.");
        }
    }

    private async Task CompleteClaimAsync(PaymentClaim claim, CancellationToken ct)
    {
        claim.Outcome = "Done";
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseClaimAsync(PaymentClaim claim)
    {
        _db.PaymentClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkUnknownAsync(PaymentClaim claim)
    {
        claim.Outcome = "Unknown";
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<PaymentView> ViewAsync(OrderPayment p, CancellationToken ct)
    {
        var refunds = await _db.RefundRecords.AsNoTracking().Where(r => r.OrderId == p.OrderId).ToListAsync(ct);
        return ToView(p, refunds);
    }

    private static PaymentView ToView(OrderPayment p, IEnumerable<RefundRecord> refunds) => new()
    {
        OrderId = p.OrderId, State = p.State, Amount = p.Amount, Currency = p.Currency, CardBrand = p.CardBrand, CardLast4 = p.CardLast4,
        PayPalOrderId = p.PayPalOrderId, AuthorizationId = p.AuthorizationId, AuthorizationStatus = p.AuthorizationStatus, AuthorizationExpiresAt = p.AuthorizationExpiresAt,
        CaptureId = p.CaptureId, CaptureStatus = p.CaptureStatus, CapturedAmount = p.CapturedAmount, PayPalFee = p.PayPalFee, NetAmount = p.NetAmount,
        RefundedAmount = p.RefundedAmount, VoidStatus = p.VoidStatus, OperatorNote = p.OperatorNote,
        Refunds = refunds.OrderBy(r => r.Seq).Select(r => new RefundView(r.RefundId, r.Amount, r.Status, r.KeyHash)).ToList(),
    };

    internal static PaymentException Map(PayPalException ex)
    {
        var status = ex.ServerError ? 502 : ex.OutcomeUnknown ? 504
            : ex.HttpStatus is >= 400 and < 500 and not (401 or 403 or 429) ? 422
            : 502;
        return new PaymentException(status, ex.Message, ex);
    }

    internal static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;
}
