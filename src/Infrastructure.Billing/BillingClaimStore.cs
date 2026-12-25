using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class BillingClaimStore(CatalogContext db, DbContextOptions<CatalogContext> options, MaxioSettings settings)
{
    private readonly string _site = Digest(settings.Subdomain.ToLowerInvariant());

    private static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    public static string CustomerReference(string userId) => "ec-" + Digest(userId)[..32];

    public BillingClaim NewClaim(string userId, int? customerId = null, string? handle = null)
    {
        var reference = handle == null ? CustomerReference(userId)
            : "es-" + Digest($"{userId}\n{settings.ProductFamilyHandle}\n{handle}")[..32];
        return new BillingClaim
        {
            Id = Digest(_site + reference), Site = _site, Reference = reference,
            CustomerId = customerId, ProductHandle = handle, CheckAfter = DateTimeOffset.UtcNow.AddMinutes(1)
        };
    }

    public async Task<bool> TryAcquireAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException && db.Database.IsInMemory()
                                   || ex is DbUpdateException update && db.Database.IsSqlServer() && IsDuplicate(update))
        {
            db.Entry(claim).State = EntityState.Detached;
            await using var fresh = new CatalogContext(options);
            if (!await fresh.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct)) throw;
            return false;
        }
    }

    private static bool IsDuplicate(DbUpdateException ex) => ex.InnerException is SqlException { Number: 2601 or 2627 };

    public Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Remove(claim);
        return db.SaveChangesAsync(ct);
    }

    public Task CompleteAsync(BillingClaim claim, int providerId, CancellationToken ct)
    {
        claim.ProviderId = providerId;
        return db.SaveChangesAsync(ct);
    }

    public Task<List<BillingClaim>> DueAsync(CancellationToken ct) => db.BillingClaims
        .Where(c => c.Site == _site && c.ProviderId == null && c.CheckAfter <= DateTimeOffset.UtcNow)
        .OrderBy(c => c.CheckAfter).Take(20).ToListAsync(ct);

    public Task DeferAsync(BillingClaim claim, CancellationToken ct)
    {
        claim.CheckAfter = DateTimeOffset.UtcNow.AddMinutes(1 << Math.Min(6, claim.Checks++));
        return db.SaveChangesAsync(ct);
    }
}
