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

        builder.Property(b => b.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(b => b.Status)
            .IsRequired()
            .HasMaxLength(50);

        builder.Property(b => b.PaymentStatus)
            .IsRequired()
            .HasMaxLength(50);

        builder.Property(b => b.Currency)
            .HasMaxLength(10);

        builder.Property(b => b.InvoiceId)
            .HasMaxLength(127);

        builder.Property(b => b.PayPalOrderId)
            .HasMaxLength(64);

        builder.Property(b => b.AuthorizationId)
            .HasMaxLength(64);

        builder.Property(b => b.AuthorizationStatus)
            .HasMaxLength(50);

        builder.Property(b => b.CaptureId)
            .HasMaxLength(64);

        builder.Property(b => b.CaptureStatus)
            .HasMaxLength(50);

        builder.Property(b => b.CapturedAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(b => b.PayPalFee)
            .HasColumnType("decimal(18,2)");

        builder.Property(b => b.NetAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(b => b.RefundedAmount)
            .HasColumnType("decimal(18,2)");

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
