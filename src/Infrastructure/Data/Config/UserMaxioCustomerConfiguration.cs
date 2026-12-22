using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class UserMaxioCustomerConfiguration : IEntityTypeConfiguration<UserMaxioCustomer>
{
    public void Configure(EntityTypeBuilder<UserMaxioCustomer> builder)
    {
        // The primary key IS the idempotency claim: the store refuses a second row for the same user
        // (a unique index would NOT be refused by the in-memory provider — the PK is).
        builder.HasKey(c => c.UserId);

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.MaxioCustomerId);

        builder.Property(c => c.CreatedAt)
            .IsRequired();
    }
}