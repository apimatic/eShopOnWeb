using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.ClaimAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BuyerConfiguration : IEntityTypeConfiguration<Buyer>
{
    public void Configure(EntityTypeBuilder<Buyer> builder)
    {
        builder.Property(b => b.IdentityGuid).IsRequired().HasMaxLength(256);
        builder.HasIndex(b => b.IdentityGuid).IsUnique();
        builder.Property(b => b.PayPalCustomerId).HasMaxLength(64);
        builder.Property(b => b.ExternalReference).IsRequired().HasMaxLength(32);
        builder.Ignore(b => b.ActivePaymentMethods);

        builder.HasMany(b => b.PaymentMethods).WithOne().HasForeignKey("BuyerId").OnDelete(DeleteBehavior.Cascade);
        builder.Metadata.FindNavigation(nameof(Buyer.PaymentMethods))?.SetPropertyAccessMode(PropertyAccessMode.Field);
    }
}

public class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.Property(p => p.Alias).HasMaxLength(50);
        builder.Property(p => p.CardId).HasMaxLength(64).IsRequired();
        builder.Property(p => p.Last4).HasMaxLength(4);
        builder.Property(p => p.CardBrand).HasMaxLength(32);
        builder.Property(p => p.Expiry).HasMaxLength(7);
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(16);
    }
}

public class OperationClaimConfiguration : IEntityTypeConfiguration<OperationClaim>
{
    public void Configure(EntityTypeBuilder<OperationClaim> builder)
    {
        builder.ToTable("OperationClaims");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(400);
        builder.Property(c => c.State).HasConversion<string>().HasMaxLength(16);
        builder.Property(c => c.Reference).HasMaxLength(128);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}
