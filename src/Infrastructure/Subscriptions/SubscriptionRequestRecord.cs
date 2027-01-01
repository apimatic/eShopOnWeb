using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>
/// The first success of a keyed switch/cancel request. Maxio has no idempotency member on those operations,
/// so the caller's key is kept here, beside the outcome.
/// </summary>
public class SubscriptionRequestRecord
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public string Operation { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public int SubscriptionId { get; set; }
    public string? TargetPlanHandle { get; set; }
    public string OutcomeJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public class SubscriptionRequestRecordConfiguration : IEntityTypeConfiguration<SubscriptionRequestRecord>
{
    public void Configure(EntityTypeBuilder<SubscriptionRequestRecord> builder)
    {
        builder.ToTable("SubscriptionRequests");
        builder.Property(r => r.UserId).HasMaxLength(450).IsRequired();
        builder.Property(r => r.Operation).HasMaxLength(20).IsRequired();
        builder.Property(r => r.IdempotencyKey).HasMaxLength(200).IsRequired();
        builder.Property(r => r.TargetPlanHandle).HasMaxLength(200);
        builder.Property(r => r.OutcomeJson).IsRequired();
        builder.HasIndex(r => new { r.UserId, r.Operation, r.IdempotencyKey }).IsUnique();
    }
}
