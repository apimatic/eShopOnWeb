using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Status)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(p => p.PayPalOrderId).HasMaxLength(128);
        builder.Property(p => p.PayPalInvoiceId).HasMaxLength(256);
        builder.Property(p => p.PayPalCustomId).HasMaxLength(256);
        builder.Property(p => p.PaymentMethodType).HasMaxLength(64);
        builder.Property(p => p.SavedPaymentMethodId).HasMaxLength(128);
        builder.Property(p => p.AuthorizationId).HasMaxLength(128);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(64);
        builder.Property(p => p.CaptureId).HasMaxLength(128);
        builder.Property(p => p.CaptureStatus).HasMaxLength(64);
        builder.Property(p => p.AuthorizationCurrency).HasMaxLength(16);
        builder.Property(p => p.CapturedCurrency).HasMaxLength(16);
        builder.Property(p => p.AuthorizationAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");

        builder.HasOne<Order>()
            .WithOne(o => o.Payment)
            .HasForeignKey<Payment>(p => p.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasAlternateKey(p => p.OrderId);

        builder.HasMany(p => p.Refunds)
            .WithOne()
            .HasForeignKey(r => r.OrderId)
            .HasPrincipalKey(p => p.OrderId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
