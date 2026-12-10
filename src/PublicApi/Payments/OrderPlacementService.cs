using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public sealed class ShipToInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

/// <summary>Places an order from catalog items using the existing Order / OrderItem model (no PayPal call).</summary>
public sealed class OrderPlacementService
{
    private const int MaxUnitsPerLine = 1000;

    private readonly CatalogContext _db;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalOptions _options;

    public OrderPlacementService(CatalogContext db, IUriComposer uriComposer, PayPalOptions options)
    {
        _db = db;
        _uriComposer = uriComposer;
        _options = options;
    }

    public async Task<Order> PlaceAsync(string? userName, IReadOnlyList<OrderLineInput>? lines, ShipToInput? shipTo, CancellationToken ct)
    {
        var user = OwnerHelper.RequireUser(userName);
        if (lines is null || lines.Count == 0)
        {
            throw PaymentException.BadRequest("At least one item is required.");
        }

        if (lines.Any(l => l.Quantity < 1 || l.Quantity > MaxUnitsPerLine))
        {
            throw PaymentException.BadRequest($"Quantity must be between 1 and {MaxUnitsPerLine}.");
        }

        var merged = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = merged.Keys.ToArray();
        var catalog = await _db.CatalogItems.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
        {
            throw PaymentException.BadRequest($"Unknown catalog item id(s): {string.Join(", ", missing)}.");
        }

        var items = catalog.OrderBy(c => c.Id).Select(c =>
        {
            var ordered = new CatalogItemOrdered(c.Id, Truncate(c.Name, 50), _uriComposer.ComposePicUri(c.PictureUri) is { Length: > 0 } p ? p : "none");
            return new OrderItem(ordered, c.Price, merged[c.Id]);
        }).ToList();

        var address = new Address(
            Or(shipTo?.Street, "N/A"), Or(shipTo?.City, "N/A"), Or(shipTo?.State, ""), Or(shipTo?.Country, "N/A"), Or(shipTo?.ZipCode, "N/A"));
        var order = new Order(user, address, items);

        var total = order.Total();
        try
        {
            PayPalMoney.Format(total, _options.Currency);
        }
        catch (ArgumentException)
        {
            throw PaymentException.BadRequest($"The order total cannot be charged in {_options.Currency}.");
        }

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);

        _db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id,
            BuyerId = user,
            Amount = total,
            Currency = _options.Currency,
            Status = PaymentStatus.AwaitingPayment,
        });
        await _db.SaveChangesAsync(ct);
        return order;
    }

    private static string Or(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
    private static string Truncate(string v, int max) => v.Length <= max ? v : v[..max];
}
