using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An in-flight claim on a billing write. The primary key refuses a second claimant.</summary>
public class BillingClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}

public class BillingContext : DbContext
{
    public BillingContext(DbContextOptions<BillingContext> options) : base(options) { }

    public DbSet<BillingClaim> Claims { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<BillingClaim>(e =>
        {
            e.ToTable("BillingClaims");
            e.HasKey(c => c.Key);
            e.Property(c => c.Key).HasMaxLength(300);
        });
    }
}

public static class BillingClaimsExtensions
{
    /// <summary>Registers the claim store in the same database as the catalog.</summary>
    public static IServiceCollection AddBillingClaims(this IServiceCollection services, IConfiguration configuration)
    {
        bool inMemory = configuration["UseOnlyInMemoryDatabase"] != null && bool.Parse(configuration["UseOnlyInMemoryDatabase"]!);
        if (inMemory)
        {
            services.AddDbContext<BillingContext>(c => c.UseInMemoryDatabase("Billing"));
        }
        else
        {
            services.AddDbContext<BillingContext>(c => c.UseSqlServer(configuration.GetConnectionString("CatalogConnection")));
        }
        services.AddScoped<BillingClaimService>();
        return services;
    }

    /// <summary>Creates the claim table when it is missing (the catalog database already exists).</summary>
    public static async Task EnsureBillingClaimsAsync(this BillingContext context)
    {
        if (context.Database.IsRelational())
        {
            await context.Database.ExecuteSqlRawAsync(
                "IF OBJECT_ID(N'[dbo].[BillingClaims]', N'U') IS NULL " +
                "CREATE TABLE [dbo].[BillingClaims] ([Key] nvarchar(300) NOT NULL PRIMARY KEY, [CreatedAtUtc] datetime2 NOT NULL)");
        }
        else
        {
            await context.Database.EnsureCreatedAsync();
        }
    }
}

public class BillingClaimService
{
    // A claim older than this is a leftover of a crashed request and no longer blocks anyone.
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(2);

    private readonly BillingContext _context;

    public BillingClaimService(BillingContext context)
    {
        _context = context;
    }

    /// <summary>
    /// Writes the claim row. The primary key refuses a second claimant; that refusal is caught here and
    /// becomes 409. Always called BEFORE the Maxio call; dispose the result to release the claim.
    /// </summary>
    public async Task<IAsyncDisposable> ClaimAsync(string key, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            _context.Claims.Add(new BillingClaim { Key = key, CreatedAtUtc = DateTime.UtcNow });
            try
            {
                await _context.SaveChangesAsync(ct);
                return new Release(this, key);
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
            {
                _context.ChangeTracker.Clear();
                if (attempt == 0 && await ExpireStaleAsync(key, ct))
                {
                    continue; // a stale claim was cleared: claim again
                }
                throw new BillingException(409, "The same operation is already in progress. Try again shortly.", ex);
            }
        }
        throw new BillingException(409, "The same operation is already in progress. Try again shortly.");
    }

    private async Task<bool> ExpireStaleAsync(string key, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - ClaimLifetime;
        var stale = await _context.Claims.FirstOrDefaultAsync(c => c.Key == key && c.CreatedAtUtc < cutoff, ct);
        if (stale == null)
        {
            return false;
        }
        _context.Claims.Remove(stale);
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _context.ChangeTracker.Clear();
        }
        return true;
    }

    private async Task ReleaseAsync(string key)
    {
        _context.ChangeTracker.Clear();
        var row = await _context.Claims.FirstOrDefaultAsync(c => c.Key == key);
        if (row != null)
        {
            _context.Claims.Remove(row);
            await _context.SaveChangesAsync();
        }
    }

    private sealed class Release : IAsyncDisposable
    {
        private readonly BillingClaimService _owner;
        private readonly string _key;

        public Release(BillingClaimService owner, string key)
        {
            _owner = owner;
            _key = key;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _owner.ReleaseAsync(_key);
            }
            catch (Exception)
            {
                // the claim expires on its own (see ClaimLifetime)
            }
        }
    }
}
