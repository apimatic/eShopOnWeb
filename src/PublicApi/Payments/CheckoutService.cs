using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineRequest(int CatalogItemId, int Quantity);
public record ShipToRequest(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record PlaceOrderRequest(List<OrderLineRequest>? Items, ShipToRequest? ShipTo);

public record PaymentView(
    string? Status, string Currency, decimal Amount, string? PayPalOrderId, string? AuthorizationId,
    string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt, string? CardBrand, string? CardLast4,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, IEnumerable<RefundView> Refunds, string? LastError);
public record RefundView(string RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record OrderLineView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record OrderView(int OrderId, string Status, DateTimeOffset OrderDate, decimal Total, string Currency,
    IEnumerable<OrderLineView> Items, PaymentView? Payment);

public class CheckoutService
{
    private readonly CatalogContext _db;
    private readonly PayPalSettings _settings;

    public CheckoutService(CatalogContext db, PayPalSettings settings)
    {
        _db = db;
        _settings = settings;
    }

    public async Task<OrderView> CreateOrderAsync(string buyerId, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count == 0)
            throw PaymentProblem.Invalid("At least one item is required.");
        if (request.Items.Any(i => i.CatalogItemId <= 0 || i.Quantity <= 0 || i.Quantity > 1000))
            throw PaymentProblem.Invalid("Every item needs a positive catalogItemId and a quantity between 1 and 1000.");

        var ids = request.Items.Select(i => i.CatalogItemId).Distinct().ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0)
            throw PaymentProblem.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        // Same item listed twice is one line; prices always come from the catalog, never from the caller.
        var lines = request.Items.GroupBy(i => i.CatalogItemId).Select(g =>
        {
            var c = catalog[g.Key];
            return new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri),
                c.Price, g.Sum(x => x.Quantity));
        }).ToList();

        var s = request.ShipTo;
        var address = new Address(
            Or(s?.Street, "Unspecified"), Or(s?.City, "Unspecified"), s?.State ?? "", Or(s?.Country, "Unspecified"), Or(s?.ZipCode, "00000"));
        var order = new Order(buyerId, address, lines);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return ToView(order, null);
    }

    public async Task<List<OrderView>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId)
            .OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o => ToView(o, payments.GetValueOrDefault(o.Id))).ToList();
    }

    public OrderView ToView(Order o, OrderPayment? p) => new(
        o.Id, o.Status.ToString(), o.OrderDate, o.Total(), _settings.Currency!,
        o.OrderItems.Select(i => new OrderLineView(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)),
        p is null ? null : ToPaymentView(p, o.Status));

    public static PaymentView ToPaymentView(OrderPayment p, OrderStatus status) => new(
        status.ToString(), p.Currency, p.Amount, p.PayPalOrderId, p.AuthorizationId, p.AuthorizationStatus, p.AuthorizationExpiresAt,
        p.CardBrand, p.CardLast4, p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount, p.RefundedAmount,
        p.Refunds.Select(r => new RefundView(r.PayPalRefundId, r.Status, r.Amount, r.IdempotencyKey, r.CreatedAt)), p.LastError);

    private static string Or(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
}
