using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Keeps claims in the catalog database. Each operation uses its own context, so that a refused save
/// leaves nothing behind in the change tracker of the request's context.
/// </summary>
public class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private const int SqlUniqueIndexViolation = 2601;
    private const int SqlPrimaryKeyViolation = 2627;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;

    public SubscriptionClaimStore(IServiceScopeFactory scopeFactory, TimeProvider time)
    {
        _scopeFactory = scopeFactory;
        _time = time;
    }

    public async Task<SubscriptionClaimAttempt?> TryClaimAsync(string customerReference, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var now = _time.GetUtcNow();

        var claim = await context.SubscriptionClaims.FindAsync(new object[] { customerReference }, cancellationToken);
        if (claim is null)
        {
            claim = new SubscriptionClaim(customerReference, now);
            context.SubscriptionClaims.Add(claim);
        }
        else if (claim.CanBeTakenOver(now, SubscriptionService.ClaimLease))
        {
            claim.TakeOver(now);
        }
        else
        {
            return null;
        }

        // The read above only chooses between insert and update. What stops a second request is the
        // database refusing this save: the primary key on insert, the concurrency token on update.
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
        catch (DbUpdateException ex) when (IsDuplicateKeyInSqlServer(ex))
        {
            return null;
        }
        catch (ArgumentException) when (context.Database.IsInMemory())
        {
            // How the in-memory provider reports a duplicate primary key.
            return null;
        }

        return new SubscriptionClaimAttempt(claim.Id, claim.AttemptId, claim.SubscriptionReference, claim.OutcomeUnknownSince);
    }

    // Kept apart, and out of line, so that the SQL client is loaded only when SQL Server reports an error.
    // AddEndpoints() scans every loaded assembly, and cannot read that one on some runtimes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsDuplicateKeyInSqlServer(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: SqlPrimaryKeyViolation or SqlUniqueIndexViolation };

    public Task<bool> RecordReferenceAsync(SubscriptionClaimAttempt attempt, string subscriptionReference,
        CancellationToken cancellationToken) =>
        ChangeHeldClaimAsync(attempt, (_, claim) => claim.AboutToCreate(subscriptionReference), cancellationToken);

    public Task CompleteAsync(SubscriptionClaimAttempt attempt, int customerId, int subscriptionId, string? subscriptionReference) =>
        ChangeHeldClaimAsync(attempt, (_, claim) => claim.Complete(customerId, subscriptionId, subscriptionReference));

    public Task MarkOutcomeUnknownAsync(SubscriptionClaimAttempt attempt, DateTimeOffset since) =>
        ChangeHeldClaimAsync(attempt, (_, claim) => claim.MarkOutcomeUnknown(since));

    public Task ReleaseAsync(SubscriptionClaimAttempt attempt) =>
        ChangeHeldClaimAsync(attempt, (context, claim) => context.SubscriptionClaims.Remove(claim));

    /// <returns>False when the claim has since been taken over, in which case nothing is changed.</returns>
    private async Task<bool> ChangeHeldClaimAsync(SubscriptionClaimAttempt attempt,
        Action<CatalogContext, SubscriptionClaim> change, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var claim = await context.SubscriptionClaims.FindAsync(new object[] { attempt.CustomerReference }, cancellationToken);
        if (claim is null || claim.AttemptId != attempt.AttemptId)
        {
            return false;
        }

        change(context, claim);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}
