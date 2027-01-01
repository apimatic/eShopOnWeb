using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public DbSet<SubscriptionSignup> SubscriptionSignups => Set<SubscriptionSignup>();
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<SubscriptionSignup>().HasKey(x => new { x.SiteId, x.UserId, x.ProductHandle });
        builder.Entity<SubscriptionSignup>().Property(x => x.UserId).HasMaxLength(128);
        builder.Entity<SubscriptionSignup>().Property(x => x.ProductHandle).HasMaxLength(128);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
