using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.Property(r => r.Currency)
            .IsRequired()
            .HasMaxLength(3);
        builder.Property(r => r.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(256);
        builder.Property(r => r.Status)
            .IsRequired()
            .HasMaxLength(64);
        builder.Property(r => r.Amount).HasColumnType("decimal(18,2)");

        builder.HasOne(r => r.Payment)
            .WithMany(p => p.Refunds)
            .HasForeignKey(r => r.PaymentId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(r => new { r.PaymentId, r.IdempotencyKey }).IsUnique();
    }
}
