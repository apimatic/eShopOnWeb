using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps subscription claims in the catalog database. Every operation uses its own context, so a refused
/// insert never stays tracked in the request's context.
/// </summary>
public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly DbContextOptions<CatalogContext> _options;

    public SubscriptionClaimStore(DbContextOptions<CatalogContext> options)
    {
        _options = options;
    }

    public async Task<SubscriptionClaim?> TryAcquireAsync(string customerReference, TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        Exception? refusal = null;

        // A second pass settles an insert that was refused because another request got there first.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var db = new CatalogContext(_options);

            // Looking first keeps an ordinary double-click from being logged as a failed save.
            var held = await db.SubscriptionClaims.FindAsync(new object[] { customerReference }, cancellationToken);
            if (held is not null)
            {
                return await TakeOverIfExpiredAsync(db, held, lifetime, cancellationToken);
            }

            var claim = new SubscriptionClaim(customerReference, Guid.NewGuid(), DateTimeOffset.UtcNow.Add(lifetime));
            db.SubscriptionClaims.Add(claim);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return claim;
            }
            // The primary key refuses the second of two simultaneous inserts: DbUpdateException on
            // SQL Server, ArgumentException in memory.
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                refusal = ex;
            }
        }

        // Refused twice with no claim to be found: this is a store failure, not a duplicate.
        ExceptionDispatchInfo.Capture(refusal!).Throw();
        return null;
    }

    private static async Task<SubscriptionClaim?> TakeOverIfExpiredAsync(CatalogContext db, SubscriptionClaim held,
        TimeSpan lifetime, CancellationToken cancellationToken)
    {
        if (held.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return null;
        }

        held.TakeOver(Guid.NewGuid(), DateTimeOffset.UtcNow.Add(lifetime));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return held;
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
    }

    public Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken) =>
        ChangeIfStillHeldAsync(claim, (db, held) => db.SubscriptionClaims.Remove(held), cancellationToken);

    public Task HoldAsync(SubscriptionClaim claim, TimeSpan lifetime, CancellationToken cancellationToken) =>
        ChangeIfStillHeldAsync(claim, (_, held) => held.ExpireAt(DateTimeOffset.UtcNow.Add(lifetime)), cancellationToken);

    private async Task ChangeIfStillHeldAsync(SubscriptionClaim claim,
        Action<CatalogContext, SubscriptionClaim> change, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        var held = await db.SubscriptionClaims.FindAsync(new object[] { claim.CustomerReference }, cancellationToken);
        if (held is null || held.Token != claim.Token)
        {
            return;
        }

        change(db, held);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Someone else took the claim over in the meantime; it is theirs now.
        }
    }
}
