using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Links an application user (JWT name) to the Maxio customer created for them.</summary>
public class MaxioCustomerLink
{
    [Key] public string UserName { get; set; } = "";
    public int? MaxioCustomerId { get; set; }
}

/// <summary>Claim taken before a subscription is created: one live subscription per shopper per plan.</summary>
public class MaxioSubscriptionClaim
{
    public string UserName { get; set; } = "";
    public string PlanHandle { get; set; } = "";
    public int? SubscriptionId { get; set; }
}

/// <summary>Claim taken before a plan (Maxio product) is created.</summary>
public class MaxioPlanClaim
{
    [Key] public string PlanHandle { get; set; } = "";
}

/// <summary>Claim taken before a currency price is created.</summary>
public class MaxioCurrencyPriceClaim
{
    public int ProductId { get; set; }
    public string Currency { get; set; } = "";
}

public class BillingContext : DbContext
{
    public BillingContext(DbContextOptions<BillingContext> options) : base(options) { }

    public DbSet<MaxioCustomerLink> CustomerLinks => Set<MaxioCustomerLink>();
    public DbSet<MaxioSubscriptionClaim> SubscriptionClaims => Set<MaxioSubscriptionClaim>();
    public DbSet<MaxioPlanClaim> PlanClaims => Set<MaxioPlanClaim>();
    public DbSet<MaxioCurrencyPriceClaim> CurrencyPriceClaims => Set<MaxioCurrencyPriceClaim>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<MaxioCustomerLink>().HasKey(x => x.UserName);
        b.Entity<MaxioSubscriptionClaim>().HasKey(x => new { x.UserName, x.PlanHandle });
        b.Entity<MaxioPlanClaim>().HasKey(x => x.PlanHandle);
        b.Entity<MaxioCurrencyPriceClaim>().HasKey(x => new { x.ProductId, x.Currency });
    }
}
