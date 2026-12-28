using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Places an order from catalog items using the app's existing Order/OrderItem model.</summary>
public class OrderPlacementService
{
    private readonly CatalogContext _db;
    private readonly PayPalOptions _options;

    public OrderPlacementService(CatalogContext db, IOptions<PayPalOptions> options)
    {
        _db = db;
        _options = options.Value;
    }

    public async Task<OrderView> PlaceAsync(string buyerId, PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Items == null || request.Items.Count == 0)
            throw new PaymentException(400, "NO_ITEMS", "An order needs at least one item.");
        if (request.Items.Count > 100)
            throw new PaymentException(400, "TOO_MANY_ITEMS", "An order may contain at most 100 lines.");
        if (request.Items.Any(i => i.Quantity < 1 || i.Quantity > 1000))
            throw new PaymentException(400, "INVALID_QUANTITY", "Quantities must be between 1 and 1000.");

        var wanted = request.Items.GroupBy(i => i.CatalogItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var ids = wanted.Keys.ToList();
        var catalog = await _db.CatalogItems.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        var missing = ids.Except(catalog.Select(c => c.Id)).ToList();
        if (missing.Count > 0)
            throw new PaymentException(404, "CATALOG_ITEM_NOT_FOUND", $"Unknown catalog item id(s): {string.Join(", ", missing)}.");

        var lines = catalog.OrderBy(c => c.Id).Select(c => new OrderItem(
            new CatalogItemOrdered(c.Id, Truncate(c.Name, 50), string.IsNullOrWhiteSpace(c.PictureUri) ? "none.png" : c.PictureUri),
            c.Price, wanted[c.Id])).ToList();

        var a = request.ShipToAddress;
        var address = new Address(a?.Street ?? "n/a", a?.City ?? "n/a", a?.State ?? "n/a", a?.Country ?? "n/a", a?.ZipCode ?? "n/a");
        var order = new Order(buyerId, address, lines);
        var total = PaymentHelpers.Cents(order.Total());
        if (total <= 0)
            throw new PaymentException(422, "NOTHING_TO_PAY", "The order total must be greater than zero.");

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);
        try
        {
            _db.OrderPayments.Add(new OrderPayment(order.Id, buyerId, total, _options.Currency!.Trim().ToUpperInvariant()));
            await _db.SaveChangesAsync(ct);
        }
        catch
        {
            // keep order and payment state together: an order without payment state would be unpayable
            _db.ChangeTracker.Clear();
            var stray = await _db.Orders.FindAsync(new object[] { order.Id }, ct);
            if (stray != null) { _db.Orders.Remove(stray); await _db.SaveChangesAsync(ct); }
            throw;
        }

        return OrderViews.Build(order, await _db.OrderPayments.Include(p => p.Refunds).FirstAsync(p => p.OrderId == order.Id, ct));
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

public static class OrderViews
{
    public static OrderView Build(Order order, OrderPayment? p)
    {
        var view = new OrderView
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = PaymentHelpers.Cents(order.Total()),
            Currency = p?.Currency,
            Status = p?.State.ToString() ?? "NoPayment",
            Items = order.OrderItems.Select(i => new OrderItemView
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Units = i.Units
            }).ToList()
        };
        if (p == null) return view;

        var counted = p.RefundedOrPendingAmount();
        view.Payment = new PaymentView
        {
            Instrument = p.PaymentInstrument,
            PayPalOrderId = p.PayPalOrderId,
            Authorization = p.AuthorizationId == null ? null : new AuthorizationView
            {
                Id = p.AuthorizationId,
                Status = p.AuthorizationStatus,
                AuthorizedAt = p.AuthorizedAt,
                ExpiresAt = p.AuthorizationExpiresAt,
                ReauthorizationCount = p.ReauthorizationCount
            },
            Capture = p.CaptureId == null ? null : new CaptureView
            {
                Id = p.CaptureId,
                Status = p.CaptureStatus,
                CapturedAmount = p.CapturedAmount,
                PayPalFee = p.PayPalFee,
                NetAmount = p.NetAmount,
                CapturedAt = p.CapturedAt
            },
            Refunds = p.Refunds.OrderBy(r => r.Id).Select(r => new RefundView
            {
                RefundId = r.PayPalRefundId,
                Status = r.Status,
                Amount = r.Amount,
                IdempotencyKey = r.IdempotencyKey
            }).ToList(),
            RefundedAmount = counted,
            RemainingRefundable = p.CapturedAmount.HasValue ? Math.Max(0, p.CapturedAmount.Value - counted) : 0
        };
        return view;
    }
}
