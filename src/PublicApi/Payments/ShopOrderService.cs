using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLine(int CatalogItemId, int Quantity);
public record ShipTo(string? Street, string? City, string? State, string? Country, string? ZipCode);

/// <summary>Places and lists orders using the existing Order/OrderItem model.</summary>
public class ShopOrderService
{
    private readonly CatalogContext _db;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalSettings _settings;

    public ShopOrderService(CatalogContext db, IUriComposer uriComposer, PayPalSettings settings)
    {
        _db = db;
        _uriComposer = uriComposer;
        _settings = settings;
    }

    public async Task<OrderView> PlaceAsync(string buyerId, IReadOnlyList<OrderLine>? lines, ShipTo? shipTo, CancellationToken ct)
    {
        if (lines == null || lines.Count == 0)
            throw new PaymentException(400, "empty_order", "An order needs at least one item.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > 999))
            throw new PaymentException(400, "invalid_quantity", "Quantity must be between 1 and 999.");

        var merged = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = merged.Keys.ToList();
        var catalog = await _db.CatalogItems.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Where(id => catalog.All(c => c.Id != id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "unknown_item", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = new List<OrderItem>();
        foreach (var id in ids)
        {
            var item = catalog.First(c => c.Id == id);
            if (decimal.Round(item.Price, _settings.CurrencyDecimals) != item.Price)
                throw new PaymentException(422, "price_precision", $"Catalog item {id} has a price that {_settings.CurrencyCode} cannot represent.");
            var ordered = new CatalogItemOrdered(item.Id, item.Name, _uriComposer.ComposePicUri(item.PictureUri ?? "") is { Length: > 0 } uri ? uri : "none");
            items.Add(new OrderItem(ordered, item.Price, merged[id]));
        }

        // The task only carries item ids and quantities; the existing Order model requires a ship-to address,
        // so a missing one is stored as an explicit placeholder rather than refusing the order.
        string Or(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
        var address = new Address(Or(shipTo?.Street, "Not provided"), Or(shipTo?.City, "Not provided"),
            shipTo?.State?.Trim() ?? "", Or(shipTo?.Country, "Not provided"), Or(shipTo?.ZipCode, "N/A"));

        var order = Order.CreateAwaitingPayment(buyerId, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(CancellationToken.None);
        return OrderView.From(order, null, _settings.CurrencyCode);
    }

    public async Task<(IReadOnlyList<OrderView> Orders, bool HasMore)> ListAsync(string buyerId, int skip, int take, CancellationToken ct)
    {
        skip = Math.Max(0, skip);
        take = Math.Clamp(take, 1, 200);
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).Skip(skip).Take(take + 1).ToListAsync(ct);
        var hasMore = orders.Count > take;
        orders = orders.Take(take).ToList();
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.Payments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        return (orders.Select(o => OrderView.From(o, payments.GetValueOrDefault(o.Id), _settings.CurrencyCode)).ToList(), hasMore);
    }
}
