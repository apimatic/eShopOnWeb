using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioClaimConfiguration : IEntityTypeConfiguration<MaxioClaim>
{
    public void Configure(EntityTypeBuilder<MaxioClaim> builder)
    {
        builder.ToTable("MaxioClaims");

        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id)
            .IsRequired()
            .HasMaxLength(400);

        builder.Property(c => c.Kind)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(c => c.UserReference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.PlanHandle)
            .HasMaxLength(256);

        builder.Property(c => c.Status)
            .IsRequired()
            .HasMaxLength(32);
    }
}
