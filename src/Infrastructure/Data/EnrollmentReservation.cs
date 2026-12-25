using System;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A write fence only, not a local copy of the subscription or its billing state.
[PrimaryKey(nameof(SiteId), nameof(CustomerId), nameof(Reference))]
public sealed class EnrollmentReservation
{
    public long SiteId { get; init; }
    public long CustomerId { get; init; }
    [System.ComponentModel.DataAnnotations.MaxLength(80)]
    public string Reference { get; init; } = null!;
    public DateTimeOffset CreatedAt { get; init; }
}
