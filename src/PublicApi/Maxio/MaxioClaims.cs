using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A claim taken before a Maxio write so that a second caller is refused before it reaches Maxio.</summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string State { get; set; } = "Claimed";
}

public class MaxioClaimContext : DbContext
{
    public MaxioClaimContext(DbContextOptions<MaxioClaimContext> options) : base(options) { }
    public DbSet<MaxioClaim> Claims => Set<MaxioClaim>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<MaxioClaim>(e =>
        {
            e.ToTable("MaxioClaims");
            e.HasKey(c => c.ClaimKey);
            e.Property(c => c.ClaimKey).HasMaxLength(300);
            e.Property(c => c.State).HasMaxLength(20);
        });
    }

    public static async Task EnsureCreatedAsync(MaxioClaimContext db)
    {
        if (!db.Database.IsRelational())
        {
            await db.Database.EnsureCreatedAsync();
            return;
        }
        await db.Database.ExecuteSqlRawAsync(
            "IF OBJECT_ID(N'[MaxioClaims]', N'U') IS NULL CREATE TABLE [MaxioClaims] (" +
            "[ClaimKey] nvarchar(300) NOT NULL PRIMARY KEY, [CreatedAt] datetime2 NOT NULL, [State] nvarchar(20) NOT NULL)");
    }
}

public class MaxioClaims
{
    // A claim that is never released (unknown outcome / crashed process) expires so it cannot block forever.
    private static readonly TimeSpan Expiry = TimeSpan.FromMinutes(10);
    private readonly MaxioClaimContext _db;

    public MaxioClaims(MaxioClaimContext db) { _db = db; }

    /// <summary>Insert-or-fail: the primary key refuses the second claim.</summary>
    public async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var existing = await _db.Claims.FindAsync(new object[] { key }, ct);
        if (existing != null && DateTime.UtcNow - existing.CreatedAt > Expiry)
        {
            _db.Claims.Remove(existing);
            try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
        }
        _db.ChangeTracker.Clear();
        _db.Claims.Add(new MaxioClaim { ClaimKey = key, CreatedAt = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.Claims.FindAsync(key);
        if (claim == null) return;
        _db.Claims.Remove(claim);
        try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { }
        _db.ChangeTracker.Clear();
    }

    /// <summary>Keep the claim but mark the outcome unknown; it expires on its own.</summary>
    public async Task MarkUnknownAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claim = await _db.Claims.FindAsync(key);
        if (claim == null) return;
        claim.State = "Unknown";
        claim.CreatedAt = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { }
        _db.ChangeTracker.Clear();
    }
}
