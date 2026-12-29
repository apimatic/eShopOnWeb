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

public record RefundDto(string RefundId, decimal Amount, string Currency, string Status, DateTimeOffset CreatedAt);

public record PaymentDto(string State, string Currency, string? PayPalOrderId, string? PaymentMethodId,
    string? AuthorizationId, string? AuthorizationStatus, decimal? AuthorizedAmount, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, decimal RefundableAmount, List<RefundDto> Refunds);

public record OrderItemDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);

public record OrderDto(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    List<OrderItemDto> Items, PaymentDto? Payment);

/// <summary>Order placement and the shopper's own order list; reuses the existing Order / OrderItem model.</summary>
public class OrderService
{
    private readonly CatalogContext _db;
    private readonly PayPalSettings _settings;

    public OrderService(CatalogContext db, PayPalSettings settings) { _db = db; _settings = settings; }

    public async Task<OrderDto> CreateAsync(string buyerId, CreateOrderInput input)
    {
        if (input.Items is null || input.Items.Count == 0)
            throw new PaymentException(400, "invalid_order", "An order needs at least one item.");
        if (input.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "invalid_order", "Quantity must be between 1 and 1000.");

        var wanted = input.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var catalog = await _db.CatalogItems.AsNoTracking().Where(c => wanted.Keys.Contains(c.Id)).ToListAsync();
        var missing = wanted.Keys.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(400, "invalid_order", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var lines = catalog.Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, c.Name, string.IsNullOrEmpty(c.PictureUri) ? "n/a" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();
        var s = input.ShipTo;
        var address = new Address(s?.Street ?? "n/a", s?.City ?? "n/a", s?.State ?? "", s?.Country ?? "n/a", s?.ZipCode ?? "n/a");
        var order = new Order(buyerId, address, lines);
        _db.Orders.Add(order);
        await _db.SaveChangesAsync();
        return ToDto(order, null, new List<OrderRefund>(), _settings.CurrencyCode);
    }

    public async Task<List<OrderDto>> ListMineAsync(string buyerId, CancellationToken ct)
    {
        var orders = await _db.Orders.AsNoTracking().Include(o => o.OrderItems)
            .Where(o => o.BuyerId == buyerId).OrderByDescending(o => o.Id).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var payments = await _db.OrderPayments.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId, ct);
        var refunds = (await _db.OrderRefunds.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct))
            .GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());
        return orders.Select(o => ToDto(o, payments.GetValueOrDefault(o.Id),
            refunds.GetValueOrDefault(o.Id) ?? new List<OrderRefund>(), _settings.CurrencyCode)).ToList();
    }

    public static decimal Refunded(IEnumerable<OrderRefund> refunds) =>
        refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).Sum(r => r.Amount);

    public static OrderDto ToDto(Order o, OrderPayment? p, List<OrderRefund> refunds, string defaultCurrency)
    {
        PaymentDto? pd = null;
        if (p is not null)
        {
            var refunded = Refunded(refunds);
            pd = new PaymentDto(o.Status.ToString(), p.Currency, p.PayPalOrderId, p.PaymentMethodId,
                p.AuthorizationId, p.AuthorizationStatus, p.AuthorizedAmount, p.AuthorizationExpiresAt,
                p.CaptureId, p.CaptureStatus, p.CapturedAmount, p.PayPalFee, p.NetAmount,
                refunded, Math.Max(0, (p.CapturedAmount ?? 0) - refunded),
                refunds.OrderBy(r => r.Id).Select(r => new RefundDto(r.PayPalRefundId, r.Amount, r.Currency, r.Status, r.CreatedAt)).ToList());
        }
        return new OrderDto(o.Id, o.Status.ToString(), o.Total(), p?.Currency ?? defaultCurrency, o.OrderDate,
            o.OrderItems.Select(i => new OrderItemDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), pd);
    }
}
