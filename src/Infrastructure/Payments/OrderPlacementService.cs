using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Places an order from catalog item ids + quantities, reusing the existing Order / OrderItem model.</summary>
public class OrderPlacementService
{
    public const int MaxQuantityPerItem = 1000;
    public const int MaxLines = 100;
    private readonly CatalogContext _db;

    public OrderPlacementService(CatalogContext db) => _db = db;

    public async Task<int> PlaceAsync(string buyerId, IReadOnlyList<PlaceOrderItem>? items, ShipToInput? shipTo, CancellationToken ct = default)
    {
        if (items is null || items.Count == 0)
            throw new PaymentException(PaymentErrorKind.BadRequest, "At least one item is required.");
        if (items.Count > MaxLines) throw new PaymentException(PaymentErrorKind.BadRequest, $"At most {MaxLines} lines per order.");
        if (items.Any(i => i.Quantity < 1 || i.Quantity > MaxQuantityPerItem))
            throw new PaymentException(PaymentErrorKind.BadRequest, $"Quantity must be between 1 and {MaxQuantityPerItem}.");

        var wanted = items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalog = await _db.CatalogItems.Where(c => wanted.Keys.Contains(c.Id)).ToListAsync(ct);
        var missing = wanted.Keys.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(PaymentErrorKind.BadRequest, $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = catalog.OrderBy(c => c.Id).Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrWhiteSpace(c.PictureUri) ? "eCatalog-item-default.png" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();

        string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "n/a" : v.Trim();
        var address = new Address(Or(shipTo?.Street), Or(shipTo?.City), Or(shipTo?.State), Or(shipTo?.Country), Or(shipTo?.ZipCode));
        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return order.Id;
    }
}
