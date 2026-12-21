using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioClaim> MaxioClaims => Set<MaxioClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<MaxioClaim>(e =>
        {
            e.HasKey(c => new { c.UserId, c.ClaimKey });
            e.Property(c => c.UserId).HasMaxLength(450);
            e.Property(c => c.ClaimKey).HasMaxLength(200);
            e.Property(c => c.Status).HasMaxLength(20).IsRequired();
        });
    }
}
