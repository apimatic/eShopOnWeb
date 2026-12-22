using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

/// <summary>
/// Subset of the spec's Product schema (maxio-spec/maxio/components/schemas/Product.yaml)
/// consumed by eShopOnWeb. A product within the configured product family is a subscribable
/// "plan". Serialized with a snake_case naming policy (price_in_cents, interval_unit,
/// require_credit_card, archived_at, ...).
/// </summary>
public class MaxioProduct
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public int PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequireCreditCard { get; set; }
    public DateTime? ArchivedAt { get; set; }
}