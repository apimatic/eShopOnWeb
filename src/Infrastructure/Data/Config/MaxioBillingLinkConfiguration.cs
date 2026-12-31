using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public sealed class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(link => link.UserId);
        builder.Property(link => link.UserId).HasMaxLength(450).IsRequired();
        builder.Property(link => link.CustomerReference).HasMaxLength(512).IsRequired();
        builder.Property(link => link.State).IsRequired();
        builder.Property(link => link.UpdatedAtUtc).IsRequired();
    }
}

public sealed class MaxioSubscriptionLinkConfiguration : IEntityTypeConfiguration<MaxioSubscriptionLink>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionLink> builder)
    {
        builder.HasKey(link => new { link.UserId, link.ProductHandle });
        builder.Property(link => link.UserId).HasMaxLength(450).IsRequired();
        builder.Property(link => link.ProductHandle).HasMaxLength(200).IsRequired();
        builder.Property(link => link.SubscriptionReference).HasMaxLength(512).IsRequired();
        builder.Property(link => link.State).IsRequired();
        builder.Property(link => link.UpdatedAtUtc).IsRequired();
    }
}
