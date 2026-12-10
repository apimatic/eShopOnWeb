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

        builder.Property(o => o.Status)
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.OwnsOne(o => o.Payment, p =>
        {
            p.WithOwner();
            p.ToTable("OrderPayments");

            p.Property(x => x.Provider).HasMaxLength(32).IsRequired();
            p.Property(x => x.ProviderOrderId).HasMaxLength(36).IsRequired();
            p.Property(x => x.InvoiceId).HasMaxLength(127).IsRequired();
            p.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            p.Property(x => x.AuthorizedAmount).HasColumnType("decimal(18,2)");
            p.Property(x => x.CardBrand).HasMaxLength(32);
            p.Property(x => x.CardLastDigits).HasMaxLength(4);
            p.Property(x => x.AuthorizationId).HasMaxLength(64).IsRequired();
            p.Property(x => x.OriginalAuthorizationId).HasMaxLength(64).IsRequired();
            p.Property(x => x.AuthorizationStatus).HasMaxLength(32).IsRequired();
            p.Property(x => x.CaptureId).HasMaxLength(64);
            p.Property(x => x.CaptureStatus).HasMaxLength(32);
            p.Property(x => x.CapturedAmount).HasColumnType("decimal(18,2)");
            p.Property(x => x.ProviderFee).HasColumnType("decimal(18,2)");
            p.Property(x => x.NetAmount).HasColumnType("decimal(18,2)");
            p.Ignore(x => x.IsCaptured);
            p.Ignore(x => x.RefundedAmount);
            p.Ignore(x => x.RefundableAmount);

            p.OwnsMany(x => x.Refunds, r =>
            {
                r.ToTable("OrderPaymentRefunds");
                r.WithOwner();
                r.HasKey(x => x.Id);
                r.Property(x => x.ProviderRefundId).HasMaxLength(64).IsRequired();
                r.Property(x => x.IdempotencyKey).HasMaxLength(64).IsRequired();
                r.Property(x => x.Amount).HasColumnType("decimal(18,2)");
                r.Property(x => x.Currency).HasMaxLength(3).IsRequired();
                r.Property(x => x.Status).HasMaxLength(32).IsRequired();
                r.Ignore(x => x.CountsAgainstCapture);
            });
            p.Navigation(x => x.Refunds).UsePropertyAccessMode(PropertyAccessMode.Field);
        });
    }
}
