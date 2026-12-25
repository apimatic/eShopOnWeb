using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<SubscriptionSignupIntent> SubscriptionSignupIntents => Set<SubscriptionSignupIntent>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<SubscriptionSignupIntent>(intent =>
        {
            intent.ToTable("SubscriptionSignupIntents");
            intent.HasKey(x => x.Key);
            intent.Property(x => x.Key)
                .HasMaxLength(SubscriptionSignupIntent.KeyMaxLength)
                .UseCollation("Latin1_General_100_BIN2");
        });
    }
}
