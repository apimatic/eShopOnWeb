using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record PlaceOrderAddress(string? Street, string? City, string? State, string? Country, string? ZipCode);

/// <summary>Places an order from catalog items, priced from the catalog, reusing the existing Order/OrderItem model.</summary>
public class OrderPlacementService
{
    private const int MaxLineQuantity = 1000;
    private readonly CatalogContext _db;

    public OrderPlacementService(CatalogContext db) => _db = db;

    public async Task<Order> PlaceAsync(string buyerId, IReadOnlyList<PlaceOrderItem>? items, PlaceOrderAddress? address, CancellationToken ct)
    {
        if (items == null || items.Count == 0)
            throw new PaymentException(400, "An order needs at least one item.");
        if (items.Any(i => i.Quantity < 1 || i.Quantity > MaxLineQuantity))
            throw new PaymentException(400, $"Quantities must be between 1 and {MaxLineQuantity}.");

        var wanted = items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        if (wanted.Values.Any(q => q > MaxLineQuantity))
            throw new PaymentException(400, $"Quantities must be between 1 and {MaxLineQuantity}.");

        var ids = wanted.Keys.ToList();
        var catalogItems = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalogItems.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = catalogItems.OrderBy(c => c.Id).Select(c =>
            new OrderItem(new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "none" : c.PictureUri), c.Price, wanted[c.Id])).ToList();

        string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "n/a" : v.Trim();
        var ship = new Address(Or(address?.Street), Or(address?.City), Or(address?.State), Or(address?.Country), Or(address?.ZipCode));

        var order = new Order(buyerId, ship, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return order;
    }
}
