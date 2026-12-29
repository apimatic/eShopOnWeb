using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Creates orders from catalog items (existing Order/OrderItem model) and reads them back with payment state.</summary>
public class OrderPlacementService
{
    private const int MaxLines = 50;
    private const int MaxUnits = 100;
    private readonly CatalogContext _db;
    private readonly PayPalSettings _settings;

    public OrderPlacementService(CatalogContext db, PayPalSettings settings) { _db = db; _settings = settings; }

    public async Task<OrderView> PlaceAsync(string buyer, PlaceOrderRequest? request, CancellationToken ct)
    {
        if (request?.Items is not { Count: > 0 } lines)
            throw PaymentException.BadRequest("items must contain at least one catalog item.");
        if (lines.Count > MaxLines) throw PaymentException.BadRequest($"At most {MaxLines} lines per order.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxUnits))
            throw PaymentException.BadRequest($"quantity must be between 1 and {MaxUnits}.");

        var merged = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = merged.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw PaymentException.BadRequest($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        // Prices always come from the catalog, never from the request.
        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri), c.Price, merged[c.Id])).ToList();

        var s = request.ShipTo;
        static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "Not provided" : v.Trim();
        var address = new Address(Or(s?.Street), Or(s?.City), s?.State ?? "", Or(s?.Country), Or(s?.ZipCode));

        var order = new Order(buyer, address, items);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return PaymentService.BuildView(order, null, [], _settings.Currency);
    }

    public async Task<List<OrderView>> ListMineAsync(string buyer, CancellationToken ct)
    {
        var orders = await _db.Orders.Include(o => o.OrderItems).Where(o => o.BuyerId == buyer).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.OrderRefunds.Where(r => ids.Contains(r.OrderId)).ToListAsync(ct)).ToLookup(r => r.OrderId);
        return orders.Select(o => PaymentService.BuildView(o, payments.GetValueOrDefault(o.Id), refunds[o.Id].ToList(), _settings.Currency)).ToList();
    }
}
