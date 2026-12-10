using System;
using System.Linq;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

/// <summary>
/// Orders whose payment was authorized, captured or refunded within a date range (inclusive), or whose payment
/// carries an invoice id (so PayPal rows can be matched to it by invoice).
/// </summary>
public class PaymentActivityInRangeSpecification : Specification<Order>
{
    public PaymentActivityInRangeSpecification(DateTimeOffset from, DateTimeOffset to)
    {
        Query
            .Where(o => o.Payment != null && (
                (o.Payment.AuthorizedAt >= from && o.Payment.AuthorizedAt <= to) ||
                (o.Payment.OriginalAuthorizedAt >= from && o.Payment.OriginalAuthorizedAt <= to) ||
                (o.Payment.CapturedAt >= from && o.Payment.CapturedAt <= to) ||
                (o.Payment.VoidedAt >= from && o.Payment.VoidedAt <= to) ||
                o.Payment.Refunds.Any(r => r.CreatedAt >= from && r.CreatedAt <= to)))
            .Include(o => o.Payment)
                .ThenInclude(p => p!.Refunds);
    }
}
