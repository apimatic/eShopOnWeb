using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.PlanHandle)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.CustomerReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Status)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(c => c.State)
            .HasMaxLength(64);

        builder.Property(c => c.LastError)
            .HasMaxLength(1024);
    }
}
