using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        var navigation = builder.Metadata.FindNavigation(nameof(Order.OrderItems));
        navigation?.SetPropertyAccessMode(PropertyAccessMode.Field);

        var refundsNavigation = builder.Metadata.FindNavigation(nameof(Order.Refunds));
        refundsNavigation?.SetPropertyAccessMode(PropertyAccessMode.Field);

        builder.Property(b => b.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(b => b.Status)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(b => b.PaymentStatus)
            .HasConversion<string>()
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(b => b.Currency)
            .HasMaxLength(3);

        builder.Property(b => b.PaymentAttemptKey)
            .HasMaxLength(128);

        builder.Property(b => b.PayPalOrderId)
            .HasMaxLength(64);

        builder.Property(b => b.AuthorizationId)
            .HasMaxLength(64);

        builder.Property(b => b.AuthorizationStatus)
            .HasMaxLength(64);

        builder.Property(b => b.CaptureId)
            .HasMaxLength(64);

        builder.Property(b => b.CaptureStatus)
            .HasMaxLength(64);

        builder.Property(b => b.CapturedAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(b => b.PayPalFee)
            .HasColumnType("decimal(18,2)");

        builder.Property(b => b.NetAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(b => b.RefundedAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(b => b.LastPaymentError)
            .HasMaxLength(1000);

        builder.HasMany(o => o.Refunds)
            .WithOne()
            .HasForeignKey(r => r.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.OwnsOne(o => o.ShipToAddress, a =>
        {
            a.WithOwner();

            a.Property(a => a.ZipCode)
                .HasMaxLength(18)
                .IsRequired();

            a.Property(a => a.Street)
                .HasMaxLength(180)
                .IsRequired();

            a.Property(a => a.State)
                .HasMaxLength(60);

            a.Property(a => a.Country)
                .HasMaxLength(90)
                .IsRequired();

            a.Property(a => a.City)
                .HasMaxLength(100)
                .IsRequired();
        });

        builder.Navigation(x => x.ShipToAddress).IsRequired();
    }
}
