using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLineInput(int CatalogItemId, int Quantity);
public record ShipToInput(string? Street, string? City, string? State, string? Country, string? ZipCode);

public class OrderPlacementService
{
    private const int MaxUnitsPerLine = 1000;
    private const int MaxLines = 100;
    private readonly CatalogContext _db;
    private readonly IUriComposer _uriComposer;

    public OrderPlacementService(CatalogContext db, IUriComposer uriComposer)
    {
        _db = db; _uriComposer = uriComposer;
    }

    /// <summary>Places an order from catalog items, priced from the catalog (never from the caller).</summary>
    public async Task<Order> PlaceAsync(string buyerId, IReadOnlyList<OrderLineInput>? lines, ShipToInput? shipTo, CancellationToken ct)
    {
        if (lines == null || lines.Count == 0) throw PaymentException.Invalid("An order needs at least one item.");
        if (lines.Count > MaxLines) throw PaymentException.Invalid($"An order may have at most {MaxLines} lines.");
        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxUnitsPerLine))
            throw PaymentException.Invalid($"Quantities must be between 1 and {MaxUnitsPerLine}.");

        var merged = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = merged.Keys.ToList();
        var items = await _db.CatalogItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var missing = ids.Except(items.Select(i => i.Id)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var orderItems = items.OrderBy(i => i.Id).Select(i =>
            new OrderItem(new CatalogItemOrdered(i.Id, i.Name, _uriComposer.ComposePicUri(i.PictureUri ?? "n/a")), i.Price, merged[i.Id])).ToList();

        var address = new Address(
            string.IsNullOrWhiteSpace(shipTo?.Street) ? "N/A" : shipTo!.Street!,
            string.IsNullOrWhiteSpace(shipTo?.City) ? "N/A" : shipTo!.City!,
            shipTo?.State ?? "",
            string.IsNullOrWhiteSpace(shipTo?.Country) ? "N/A" : shipTo!.Country!,
            string.IsNullOrWhiteSpace(shipTo?.ZipCode) ? "N/A" : shipTo!.ZipCode!);

        var order = new Order(buyerId, address, orderItems);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        return order;
    }
}
