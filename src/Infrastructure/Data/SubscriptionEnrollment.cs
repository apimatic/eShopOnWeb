using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// An admission record, not a copy of the subscription. Maxio owns all billing state.
public sealed class SubscriptionEnrollment
{
    [MaxLength(64)]
    public string Id { get; set; } = null!;

    public DateTimeOffset ReservedAt { get; set; }
}
