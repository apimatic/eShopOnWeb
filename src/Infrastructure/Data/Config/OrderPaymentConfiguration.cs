using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderPaymentConfiguration : IEntityTypeConfiguration<OrderPayment>
{
    public void Configure(EntityTypeBuilder<OrderPayment> builder)
    {
        builder.Property(p => p.Currency)
            .IsRequired()
            .HasMaxLength(3);

        builder.Property(p => p.Status)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(p => p.PayPalOrderId).HasMaxLength(128);
        builder.Property(p => p.CustomId).HasMaxLength(255);
        builder.Property(p => p.InvoiceId).HasMaxLength(127);
        builder.Property(p => p.AuthorizationId).HasMaxLength(128);
        builder.Property(p => p.AuthorizationStatus).HasMaxLength(64);
        builder.Property(p => p.CaptureId).HasMaxLength(128);
        builder.Property(p => p.CaptureStatus).HasMaxLength(64);
        builder.Property(p => p.CardBrand).HasMaxLength(64);
        builder.Property(p => p.CardLast4).HasMaxLength(4);

        builder.Property(p => p.AuthorizedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.CapturedAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.PayPalFee).HasColumnType("decimal(18,2)");
        builder.Property(p => p.NetAmount).HasColumnType("decimal(18,2)");
        builder.Property(p => p.RefundedAmount).HasColumnType("decimal(18,2)");

        builder.HasIndex(p => p.OrderId).IsUnique();
        builder.HasIndex(p => p.PayPalOrderId);
        builder.HasIndex(p => p.InvoiceId);
        builder.HasIndex(p => p.CustomId);
        builder.HasIndex(p => p.AuthorizationId);
        builder.HasIndex(p => p.CaptureId);
    }
}
