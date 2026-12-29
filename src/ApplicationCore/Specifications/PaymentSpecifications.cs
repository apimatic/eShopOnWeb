using System;
using System.Linq;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class OrderWithPaymentByIdSpec : Specification<Order>
{
    public OrderWithPaymentByIdSpec(int orderId)
    {
        Query
            .Where(o => o.Id == orderId)
            .Include(o => o.OrderItems)
            .Include(o => o.Payment!)
            .ThenInclude(p => p.Refunds);
    }
}

public class OrdersWithPaymentByBuyerSpec : Specification<Order>
{
    public OrdersWithPaymentByBuyerSpec(string buyerId)
    {
        Query
            .Where(o => o.BuyerId == buyerId)
            .Include(o => o.OrderItems)
            .Include(o => o.Payment!)
            .ThenInclude(p => p.Refunds)
            .OrderByDescending(o => o.Id);
    }
}

/// <summary>Orders whose capture or refunds happened near a date range (for reconciliation).</summary>
public class OrdersWithMoneyMovementBetweenSpec : Specification<Order>
{
    public OrdersWithMoneyMovementBetweenSpec(DateTimeOffset from, DateTimeOffset to)
    {
        Query
            .Where(o => o.Payment != null &&
                ((o.Payment.CaptureId != null && o.Payment.CapturedAt >= from && o.Payment.CapturedAt <= to) ||
                 o.Payment.Refunds.Any(r => r.CreatedAt >= from && r.CreatedAt <= to)))
            .Include(o => o.Payment!)
            .ThenInclude(p => p.Refunds);
    }
}

public class SavedCardsByOwnerSpec : Specification<SavedCard>
{
    public SavedCardsByOwnerSpec(string ownerId)
    {
        Query.Where(c => c.OwnerId == ownerId).OrderBy(c => c.Id);
    }
}

public class SavedCardByOwnerAndIdSpec : Specification<SavedCard>
{
    public SavedCardByOwnerAndIdSpec(string ownerId, string paymentMethodId)
    {
        Query.Where(c => c.OwnerId == ownerId && c.PaymentMethodId == paymentMethodId);
    }
}
