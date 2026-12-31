using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingWriteStore(CatalogContext database)
{
    public async Task<BillingWriteClaim?> TryAcquireAsync(string destination, string reference, CancellationToken ct)
    {
        var claim = new BillingWriteClaim
        {
            Id = Hash($"{destination}\n{reference}"),
            Reference = reference,
            CreatedAt = DateTimeOffset.UtcNow
        };

        database.BillingWriteClaims.Add(claim);
        try
        {
            await database.SaveChangesAsync(ct);
            return claim;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            database.Entry(claim).State = EntityState.Detached;
            return null;
        }
        catch (ArgumentException) when (database.Database.IsInMemory())
        {
            // The in-memory provider throws ArgumentException for a duplicate primary key.
            database.Entry(claim).State = EntityState.Detached;
            return null;
        }
    }

    public Task CompleteAsync(BillingWriteClaim claim, int providerId, CancellationToken ct)
    {
        claim.ProviderId = providerId;
        return database.SaveChangesAsync(ct);
    }

    public Task ReleaseAsync(BillingWriteClaim claim, CancellationToken ct)
    {
        database.BillingWriteClaims.Remove(claim);
        return database.SaveChangesAsync(ct);
    }

    public async Task RecordObservedAsync(string destination, string reference, int providerId, CancellationToken ct)
    {
        var claim = await database.BillingWriteClaims.FindAsync([Hash($"{destination}\n{reference}")], ct);
        if (claim is { ProviderId: null })
        {
            await CompleteAsync(claim, providerId, ct);
        }
    }

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
