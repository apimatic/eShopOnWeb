using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum ClaimAcquisition
{
    Acquired = 0,
    Existing = 1
}

public sealed record ClaimResult<T>(ClaimAcquisition Outcome, T Claim);

public interface ISubscriptionClaimStore
{
    Task<ClaimResult<CustomerClaim>> TryClaimCustomerAsync(string userId, string reference, CancellationToken cancellationToken);
    Task CompleteCustomerClaimAsync(string userId, int maxioCustomerId, CancellationToken cancellationToken);
    Task MarkCustomerClaimUnknownAsync(string userId, CancellationToken cancellationToken);
    Task ReleaseCustomerClaimAsync(string userId, CancellationToken cancellationToken);
    Task<CustomerClaim?> GetCustomerClaimAsync(string userId, CancellationToken cancellationToken);

    Task<ClaimResult<SubscriptionClaim>> TryClaimSubscriptionAsync(string userId, string planHandle, string reference, CancellationToken cancellationToken);
    Task CompleteSubscriptionClaimAsync(string userId, string planHandle, int maxioSubscriptionId, CancellationToken cancellationToken);
    Task MarkSubscriptionClaimUnknownAsync(string userId, string planHandle, CancellationToken cancellationToken);
    Task ReleaseSubscriptionClaimAsync(string userId, string planHandle, CancellationToken cancellationToken);
    Task<SubscriptionClaim?> GetSubscriptionClaimAsync(string userId, string planHandle, CancellationToken cancellationToken);
}

public sealed class SubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly CatalogContext _db;

    public SubscriptionClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<ClaimResult<CustomerClaim>> TryClaimCustomerAsync(string userId, string reference, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new CustomerClaim
        {
            UserId = userId,
            Reference = reference,
            Status = BillingClaimStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            _db.CustomerClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return new ClaimResult<CustomerClaim>(ClaimAcquisition.Acquired, claim);
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            if (_db.Entry(claim).State != EntityState.Detached)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.CustomerClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return new ClaimResult<CustomerClaim>(ClaimAcquisition.Existing, existing);
        }
    }

    public async Task CompleteCustomerClaimAsync(string userId, int maxioCustomerId, CancellationToken cancellationToken)
    {
        var claim = await _db.CustomerClaims.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.MaxioCustomerId = maxioCustomerId;
        claim.Status = BillingClaimStatus.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkCustomerClaimUnknownAsync(string userId, CancellationToken cancellationToken)
    {
        var claim = await _db.CustomerClaims.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.Status = BillingClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseCustomerClaimAsync(string userId, CancellationToken cancellationToken)
    {
        var claim = await _db.CustomerClaims.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        _db.CustomerClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public Task<CustomerClaim?> GetCustomerClaimAsync(string userId, CancellationToken cancellationToken) =>
        _db.CustomerClaims.AsNoTracking().FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);

    public async Task<ClaimResult<SubscriptionClaim>> TryClaimSubscriptionAsync(
        string userId,
        string planHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new SubscriptionClaim
        {
            UserId = userId,
            PlanHandle = planHandle,
            Reference = reference,
            Status = BillingClaimStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            _db.SubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return new ClaimResult<SubscriptionClaim>(ClaimAcquisition.Acquired, claim);
        }
        catch (Exception ex) when (IsDuplicateKeyException(ex))
        {
            if (_db.Entry(claim).State != EntityState.Detached)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.SubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == userId && c.PlanHandle == planHandle, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return new ClaimResult<SubscriptionClaim>(ClaimAcquisition.Existing, existing);
        }
    }

    public async Task CompleteSubscriptionClaimAsync(
        string userId,
        string planHandle,
        int maxioSubscriptionId,
        CancellationToken cancellationToken)
    {
        var claim = await _db.SubscriptionClaims
            .FirstOrDefaultAsync(c => c.UserId == userId && c.PlanHandle == planHandle, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.MaxioSubscriptionId = maxioSubscriptionId;
        claim.Status = BillingClaimStatus.Completed;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkSubscriptionClaimUnknownAsync(string userId, string planHandle, CancellationToken cancellationToken)
    {
        var claim = await _db.SubscriptionClaims
            .FirstOrDefaultAsync(c => c.UserId == userId && c.PlanHandle == planHandle, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.Status = BillingClaimStatus.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseSubscriptionClaimAsync(string userId, string planHandle, CancellationToken cancellationToken)
    {
        var claim = await _db.SubscriptionClaims
            .FirstOrDefaultAsync(c => c.UserId == userId && c.PlanHandle == planHandle, cancellationToken);
        if (claim is null)
        {
            return;
        }

        _db.SubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public Task<SubscriptionClaim?> GetSubscriptionClaimAsync(string userId, string planHandle, CancellationToken cancellationToken) =>
        _db.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserId == userId && c.PlanHandle == planHandle, cancellationToken);

    private static bool IsDuplicateKeyException(Exception exception)
    {
        return exception is DbUpdateException
            or ArgumentException
            or InvalidOperationException;
    }
}
