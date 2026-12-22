using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    /// <summary>
    /// Maps Identity users to their Maxio customer. The primary key (the Identity user id) is what
    /// refuses a duplicate claim before any Maxio call is made — see <see cref="MaxioCustomerLink"/>.
    /// </summary>
    public DbSet<MaxioCustomerLink> MaxioCustomerLinks { get; set; }

    /// <summary>
    /// Guarantees one Maxio subscription per (user, plan) pair. The primary key
    /// ("{userId}:{productHandle}") is what refuses a duplicate claim — see <see cref="MaxioSubscriptionClaim"/>.
    /// </summary>
    public DbSet<MaxioSubscriptionClaim> MaxioSubscriptionClaims { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);

        // Maxio subscription-billing claim rows. The claim keys are string PRIMARY KEYS on purpose:
        // the in-memory provider (used with UseOnlyInMemoryDatabase=true) enforces primary-key
        // uniqueness but not unique indexes, so a primary key is the one duplicate refusal that
        // holds on every provider this app runs against.
        builder.Entity<MaxioCustomerLink>(entity =>
        {
            entity.HasKey(link => link.UserId);
            entity.Property(link => link.UserId).HasMaxLength(64).IsRequired();
            entity.Property(link => link.State).HasConversion<string>().HasMaxLength(16);
        });

        builder.Entity<MaxioSubscriptionClaim>(entity =>
        {
            entity.HasKey(claim => claim.ClaimKey);
            entity.Property(claim => claim.ClaimKey).HasMaxLength(200).IsRequired();
            entity.Property(claim => claim.Reference).HasMaxLength(200).IsRequired();
            entity.Property(claim => claim.State).HasConversion<string>().HasMaxLength(16);
        });
    }
}
