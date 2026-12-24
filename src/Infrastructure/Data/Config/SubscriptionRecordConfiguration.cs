using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionRecordConfiguration : IEntityTypeConfiguration<SubscriptionRecord>
{
    public void Configure(EntityTypeBuilder<SubscriptionRecord> builder)
    {
        builder.ToTable("SubscriptionRecords");

        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).HasMaxLength(512);

        builder.Property(s => s.UserId)
            .IsRequired()
            .HasMaxLength(450);

        builder.Property(s => s.PlanHandle)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(s => s.Reference)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(s => s.PlanName).HasMaxLength(255);
        builder.Property(s => s.Currency).HasMaxLength(10);
        builder.Property(s => s.State).HasMaxLength(50);

        builder.Property(s => s.Status)
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.HasIndex(s => s.UserId);
    }
}