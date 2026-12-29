using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record OrderLine(int CatalogItemId, int Quantity);
public record ShippingAddress(string Street, string City, string? State, string Country, string ZipCode);

/// <summary>Places an order from catalog prices using the app's existing Order/OrderItem model and starts its payment record.</summary>
public class PaymentOrderService
{
    private readonly CatalogContext _db;
    private readonly IUriComposer _uriComposer;
    private readonly PayPalOptions _options;

    public PaymentOrderService(CatalogContext db, IUriComposer uriComposer, PayPalOptions options)
    {
        _db = db;
        _uriComposer = uriComposer;
        _options = options;
    }

    public async Task<OrderView> CreateAsync(string buyerId, IReadOnlyList<OrderLine>? lines, ShippingAddress? address, CancellationToken ct)
    {
        if (lines is null || lines.Count == 0) throw PaymentException.Invalid("An order needs at least one item.");
        if (lines.Any(l => l.Quantity is < 1 or > 1000)) throw PaymentException.Invalid("Quantity must be between 1 and 1000.");
        if (address is null || string.IsNullOrWhiteSpace(address.Street) || string.IsNullOrWhiteSpace(address.City)
            || string.IsNullOrWhiteSpace(address.Country) || string.IsNullOrWhiteSpace(address.ZipCode))
            throw PaymentException.Invalid("A shipping address (street, city, country, zipCode) is required.");

        var wanted = lines.GroupBy(l => l.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0) throw PaymentException.Invalid($"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var items = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, _uriComposer.ComposePicUri(c.PictureUri)), c.Price, wanted[c.Id])).ToList();
        var order = new Order(buyerId, new Address(address.Street, address.City, address.State ?? string.Empty, address.Country, address.ZipCode), items);
        var total = order.Total();
        if (total <= 0) throw PaymentException.Invalid("Order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        var payment = new OrderPayment { OrderId = order.Id, BuyerId = buyerId, Currency = _options.CurrencyCode, Total = total };
        _db.OrderPayments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return PaymentService.ToView(order, payment, Array.Empty<PaymentRefund>());
    }
}
