using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = MaxioClaimStore.PENDING;
    public string? ResultId { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
}

/// <summary>Holds claims the app owns; the primary key is what refuses a second claim.</summary>
public class MaxioClaimContext : DbContext
{
    public MaxioClaimContext(DbContextOptions<MaxioClaimContext> options) : base(options) { }

    public DbSet<MaxioClaim> Claims => Set<MaxioClaim>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MaxioClaim>(e =>
        {
            e.ToTable("MaxioClaims");
            e.HasKey(c => c.Key);
            e.Property(c => c.Key).HasMaxLength(300);
            e.Property(c => c.Status).HasMaxLength(20);
            e.Property(c => c.ResultId).HasMaxLength(100);
        });
    }
}

public static class MaxioClaimRegistration
{
    public static IServiceCollection AddMaxioClaims(this IServiceCollection services, IConfiguration configuration)
    {
        bool inMemory = configuration["UseOnlyInMemoryDatabase"] != null && bool.Parse(configuration["UseOnlyInMemoryDatabase"]!);
        services.AddDbContextFactory<MaxioClaimContext>(o =>
        {
            if (inMemory)
            {
                o.UseInMemoryDatabase("MaxioClaims");
            }
            else
            {
                o.UseSqlServer(configuration.GetConnectionString("CatalogConnection"));
            }
        });
        return services;
    }

    /// <summary>Creates the claims table next to the catalog tables (no-op when it exists).</summary>
    public static void EnsureClaimTable(IServiceProvider provider)
    {
        var factory = provider.GetRequiredService<IDbContextFactory<MaxioClaimContext>>();
        using var db = factory.CreateDbContext();
        if (db.Database.IsRelational())
        {
            var creator = db.GetService<IRelationalDatabaseCreator>();
            if (!creator.Exists())
            {
                creator.Create();
            }
            try
            {
                creator.CreateTables();
            }
            catch (Exception)
            {
                // the table already exists
            }
        }
        else
        {
            db.Database.EnsureCreated();
        }
    }
}

public class MaxioClaimStore
{
    public const string PENDING = "pending";
    public const string DONE = "done";

    /// <summary>A pending claim older than this is taken over (its owner died).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly IDbContextFactory<MaxioClaimContext> _factory;

    public MaxioClaimStore(IDbContextFactory<MaxioClaimContext> factory)
    {
        _factory = factory;
    }

    /// <summary>Inserts the claim; the primary key refuses it when another caller holds it.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        await using var db = _factory.CreateDbContext();
        db.Claims.Add(new MaxioClaim { Key = key, Status = PENDING, ClaimedAtUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    public async Task CompleteAsync(string key, string? resultId)
    {
        await using var db = _factory.CreateDbContext();
        var row = await db.Claims.FindAsync(key);
        if (row == null) return;
        row.Status = DONE;
        row.ResultId = resultId;
        await db.SaveChangesAsync();
    }

    public async Task ReleaseAsync(string key)
    {
        await using var db = _factory.CreateDbContext();
        var row = await db.Claims.FindAsync(key);
        if (row == null) return;
        db.Claims.Remove(row);
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { }
    }

    public async Task<MaxioClaim?> GetAsync(string key, CancellationToken ct)
    {
        await using var db = _factory.CreateDbContext();
        return await db.Claims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    /// <summary>
    /// claim → work → record the result. A second caller waits (bounded by <paramref name="ct"/>) for the first to
    /// settle and answers with the result recorded on the claim; if the first was refused and released, it takes the claim.
    /// </summary>
    public async Task<T> RunOnceAsync<T>(string key, Func<CancellationToken, Task<(T Value, string? ResultId)>> create,
        Func<string?, CancellationToken, Task<T>> fetchSettled, CancellationToken ct)
    {
        while (true)
        {
            if (await TryClaimAsync(key, ct))
            {
                try
                {
                    var (value, resultId) = await create(ct);
                    await CompleteAsync(key, resultId);
                    return value;
                }
                catch
                {
                    await ReleaseAsync(key);
                    throw;
                }
            }

            var row = await GetAsync(key, ct);
            if (row == null) continue; // released: take it
            if (row.Status == DONE)
            {
                return await fetchSettled(row.ResultId, ct);
            }
            if (DateTime.UtcNow - row.ClaimedAtUtc > StaleAfter)
            {
                await ReleaseAsync(key);
                continue;
            }
            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                throw new BillingException(409, "An identical request is still in progress; try again shortly.");
            }
        }
    }

    /// <summary>Serialises transitions on one subscription: waits for the lock, runs, releases.</summary>
    public async Task<T> WithLockAsync<T>(string key, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        while (true)
        {
            if (await TryClaimAsync(key, ct)) break;
            var row = await GetAsync(key, ct);
            if (row != null && DateTime.UtcNow - row.ClaimedAtUtc > StaleAfter)
            {
                await ReleaseAsync(key);
                continue;
            }
            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                throw new BillingException(409, "Another change to this subscription is still in progress; try again shortly.");
            }
        }
        try
        {
            return await work(ct);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }
}
