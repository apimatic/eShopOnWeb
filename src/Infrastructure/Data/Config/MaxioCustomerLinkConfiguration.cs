using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        // The primary key IS the duplicate-prevention claim: one row per eShopOnWeb
        // user, refused by the store (including the in-memory provider) on the second
        // claim, before any Maxio call is made.
        builder.HasKey(l => l.UserId);

        builder.Property(l => l.UserId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(l => l.Reference)
            .IsRequired()
            .HasMaxLength(256);
    }
}