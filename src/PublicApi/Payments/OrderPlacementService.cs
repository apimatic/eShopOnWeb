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

public class OrderPlacementService
{
    private readonly CatalogContext _db;
    private readonly PayPalSettings _settings;

    public OrderPlacementService(CatalogContext db, PayPalSettings settings) { _db = db; _settings = settings; }

    /// <summary>Creates a standard eShop Order (existing model) plus its payment state, awaiting payment.</summary>
    public async Task<(int OrderId, decimal Total)> PlaceAsync(string buyerId, IReadOnlyList<OrderLineRequest>? lines, ShipToRequest? shipTo, CancellationToken ct)
    {
        if (lines == null || lines.Count == 0)
            throw new PaymentException(400, "An order needs at least one item.");
        if (lines.Any(l => l.Quantity <= 0 || l.Quantity > 1000))
            throw new PaymentException(400, "Quantities must be between 1 and 1000.");

        var merged = lines.GroupBy(l => l.CatalogItemId).Select(g => new OrderLineRequest(g.Key, g.Sum(x => x.Quantity))).ToList();
        var ids = merged.Select(m => m.CatalogItemId).ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var missing = ids.Where(i => !catalog.ContainsKey(i)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = merged.Select(m =>
        {
            var c = catalog[m.CatalogItemId];
            var snapshot = new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrWhiteSpace(c.PictureUri) ? "none" : c.PictureUri);
            return new OrderItem(snapshot, c.Price, m.Quantity);   // price comes from the catalog, never the caller
        }).ToList();

        var address = new Address(shipTo?.Street ?? "n/a", shipTo?.City ?? "n/a", shipTo?.State ?? "", shipTo?.Country ?? "n/a", shipTo?.ZipCode ?? "n/a");
        var order = new Order(buyerId, address, items);
        var total = order.Total();
        if (decimal.Round(total, 2) != total || total <= 0)
            throw new PaymentException(422, "The order total is not a positive amount with at most two decimals.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        _db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id,
            BuyerId = buyerId,
            Amount = total,
            Currency = _settings.Currency,
            Status = PaymentStatuses.AwaitingPayment
        });
        await _db.SaveChangesAsync(ct);
        return (order.Id, total);
    }

    public async Task<List<object>> MyOrdersAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var pays = await _db.OrderPayments.Include(p => p.Refunds).Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return orders.Select(o =>
        {
            pays.TryGetValue(o.Id, out var p);
            return (object)new
            {
                orderId = o.Id,
                orderDate = o.OrderDate,
                total = o.Total(),
                currency = p?.Currency ?? _settings.Currency,
                items = o.OrderItems.Select(i => new { catalogItemId = i.ItemOrdered.CatalogItemId, name = i.ItemOrdered.ProductName, unitPrice = i.UnitPrice, units = i.Units }),
                payment = p == null ? null : PaymentService.ToView(p)
            };
        }).ToList();
    }
}
