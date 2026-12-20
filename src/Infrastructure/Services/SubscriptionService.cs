using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Orchestrates the subscribe flow. Maxio is the system of record; the local mapping makes
/// repeat calls idempotent. Deterministic uniqueness tokens + stable references protect
/// against concurrent double-clicks and retries with an ambiguous outcome.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private readonly IMaxioBillingClient _client;
    private readonly SubscriptionContext _db;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public SubscriptionService(IMaxioBillingClient client, SubscriptionContext db,
        IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = await _client.ListProductsAsync(_options.ProductFamilyHandle, cancellationToken);
        return products
            .Where(p => p.ArchivedAt is null)
            .Select(p => new SubscriptionPlan(p.Handle, p.Name, p.Description, p.PriceInCents,
                p.Interval, p.IntervalUnit, p.RequiresPaymentMethod))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionView> SubscribeAsync(string userId, string email, string planHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(planHandle);

        var plan = (await ListPlansAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var reference = BuildSubscriptionReference(userId, plan.Handle);
        var gate = _locks.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var local = await _db.UserSubscriptions
                .SingleOrDefaultAsync(s => s.UserId == userId && s.PlanHandle == plan.Handle, cancellationToken);
            if (local is not null)
            {
                var current = await ReadBackAsync(local, plan, cancellationToken);
                if (current is not null)
                {
                    return current;
                }

                // The upstream subscription is gone (e.g. purged in the sandbox). Start over.
                _db.UserSubscriptions.Remove(local);
                await _db.SaveChangesAsync(cancellationToken);
            }

            var existing = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return await PersistAsync(userId, plan, existing, cancellationToken);
            }

            var customerId = await EnsureCustomerAsync(userId, email, cancellationToken);
            var created = await CreateSubscriptionAsync(customerId, plan, reference, cancellationToken);
            return await PersistAsync(userId, plan, created, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionView>> GetSubscriptionsAsync(string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var rows = await _db.UserSubscriptions.Where(s => s.UserId == userId).ToListAsync(cancellationToken);

        // The in-memory database loses rows on restart. References are stable, so recover any
        // subscriptions belonging to this user from Maxio rather than showing an empty account.
        if (rows.Count == 0)
        {
            foreach (var plan in await ListPlansAsync(cancellationToken))
            {
                var reference = BuildSubscriptionReference(userId, plan.Handle);
                var found = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (found is not null)
                {
                    rows.Add(new UserSubscription
                    {
                        UserId = userId,
                        PlanHandle = plan.Handle,
                        PlanName = plan.Name,
                        PriceInCents = found.PriceInCents != 0 ? found.PriceInCents : plan.PriceInCents,
                        State = found.State,
                        NextBillingAt = found.NextAssessmentAt ?? found.CurrentPeriodEndsAt,
                        MaxioCustomerId = found.CustomerId,
                        MaxioSubscriptionId = found.Id,
                        Reference = reference,
                        CreatedAtUtc = DateTimeOffset.UtcNow,
                        UpdatedAtUtc = DateTimeOffset.UtcNow
                    });
                }
            }

            if (rows.Count > 0)
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
        }

        var stale = new List<UserSubscription>();
        var views = new List<SubscriptionView>();
        foreach (var row in rows)
        {
            MaxioSubscription? remote;
            try
            {
                remote = await _client.GetSubscriptionAsync(row.MaxioSubscriptionId, cancellationToken);
            }
            catch (MaxioApiException ex)
            {
                // A transient upstream failure must not hide the last known state.
                _logger.LogWarning(ex, "Could not refresh subscription {SubscriptionId} for user {UserId}",
                    row.MaxioSubscriptionId, userId);
                views.Add(row.ToView());
                continue;
            }

            if (remote is null)
            {
                stale.Add(row);
                continue;
            }

            row.UpdateFromMaxio(remote, new SubscriptionPlan(row.PlanHandle, row.PlanName, null,
                row.PriceInCents, 0, string.Empty, false));
            views.Add(row.ToView());
        }

        if (stale.Count > 0)
        {
            _db.UserSubscriptions.RemoveRange(stale);
        }

        if (stale.Count > 0 || views.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        return views.OrderBy(v => v.PlanHandle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<long> EnsureCustomerAsync(string userId, string email, CancellationToken cancellationToken)
    {
        var reference = $"eshop-user:{userId}";
        var existing = await _client.FindCustomerIdByReferenceAsync(reference, cancellationToken);
        if (existing.HasValue)
        {
            return existing.Value;
        }

        var (firstName, lastName) = NamePartsFromEmail(email);

        try
        {
            return await _client.CreateCustomerAsync(reference, email, firstName, lastName,
                DeterministicToken(reference), cancellationToken);
        }
        catch (MaxioDuplicateSubmissionException)
        {
            // The token may have been spent by a request whose response was lost. Read back
            // (briefly waiting for a concurrent request to finish) before retrying; if no
            // customer exists, the spent token came from a failed request.
            existing = await ReadCustomerBackAsync(reference, cancellationToken);
            if (existing.HasValue)
            {
                return existing.Value;
            }

            return await CreateCustomerWithFreshTokenAsync(reference, email, firstName, lastName, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            // A concurrent request may have won on the unique customer reference.
            existing = await ReadCustomerBackAsync(reference, cancellationToken);
            if (existing.HasValue)
            {
                return existing.Value;
            }

            throw;
        }
    }

    private async Task<long> CreateCustomerWithFreshTokenAsync(string reference, string email,
        string firstName, string lastName, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.CreateCustomerAsync(reference, email, firstName, lastName,
                Guid.NewGuid().ToString("N"), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var existing = await ReadCustomerBackAsync(reference, cancellationToken);
            if (existing.HasValue)
            {
                return existing.Value;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan,
        string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.CreateSubscriptionAsync(customerId, plan.Handle, reference,
                DeterministicToken(reference), cancellationToken);
        }
        catch (MaxioDuplicateSubmissionException)
        {
            var existing = await ReadSubscriptionBackAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            // A 422 spends the token without creating anything; retry with a fresh token.
            return await _client.CreateSubscriptionAsync(customerId, plan.Handle, reference,
                Guid.NewGuid().ToString("N"), cancellationToken);
        }
    }

    private async Task<long?> ReadCustomerBackAsync(string reference, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var found = await _client.FindCustomerIdByReferenceAsync(reference, cancellationToken);
            if (found.HasValue)
            {
                return found;
            }

            if (attempt < 2)
            {
                await Task.Delay(200 * (attempt + 1), cancellationToken);
            }
        }

        return null;
    }

    private async Task<MaxioSubscription?> ReadSubscriptionBackAsync(string reference, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var found = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            if (attempt < 2)
            {
                await Task.Delay(200 * (attempt + 1), cancellationToken);
            }
        }

        return null;
    }

    private async Task<SubscriptionView?> ReadBackAsync(UserSubscription local, SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        MaxioSubscription? remote;
        try
        {
            remote = await _client.GetSubscriptionAsync(local.MaxioSubscriptionId, cancellationToken);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning(ex, "Could not refresh subscription {SubscriptionId}", local.MaxioSubscriptionId);
            return local.ToView();
        }

        if (remote is null)
        {
            return null;
        }

        local.UpdateFromMaxio(remote, plan);
        await _db.SaveChangesAsync(cancellationToken);
        return local.ToView();
    }

    private async Task<SubscriptionView> PersistAsync(string userId, SubscriptionPlan plan,
        MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        var entity = await _db.UserSubscriptions
            .SingleOrDefaultAsync(s => s.UserId == userId && s.PlanHandle == plan.Handle, cancellationToken);

        if (entity is null)
        {
            entity = new UserSubscription
            {
                UserId = userId,
                PlanHandle = plan.Handle,
                Reference = subscription.Reference ?? BuildSubscriptionReference(userId, plan.Handle),
                MaxioCustomerId = subscription.CustomerId,
                MaxioSubscriptionId = subscription.Id,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            entity.UpdateFromMaxio(subscription, plan);
            _db.UserSubscriptions.Add(entity);

            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another instance won the race on the unique index. Return the winner.
                _db.Entry(entity).State = EntityState.Detached;
                var winner = await _db.UserSubscriptions
                    .SingleOrDefaultAsync(s => s.UserId == userId && s.PlanHandle == plan.Handle, cancellationToken);
                if (winner is not null)
                {
                    return winner.ToView();
                }

                throw;
            }
        }
        else
        {
            entity.MaxioCustomerId = subscription.CustomerId;
            entity.MaxioSubscriptionId = subscription.Id;
            entity.UpdateFromMaxio(subscription, plan);
            await _db.SaveChangesAsync(cancellationToken);
        }

        return entity.ToView();
    }

    private static string BuildSubscriptionReference(string userId, string planHandle) =>
        $"eshop-subscription:{userId}:{planHandle}";

    /// <summary>
    /// Maxio scopes uniqueness tokens to site + API key and spends them on first receipt.
    /// A deterministic token makes retries and concurrent requests collapse into one
    /// duplicate-prevention conflict, which we resolve with a lookup by stable reference.
    /// </summary>
    private static string DeterministicToken(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(hash.AsSpan(0, 16)).ToString("N");
    }

    private static (string First, string Last) NamePartsFromEmail(string email)
    {
        var local = email.Split('@', 2)[0];
        var parts = local.Split(new[] { '.', '_', '+', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "eShop";
        var last = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "Subscriber";
        return (Truncate(first, 50), Truncate(last, 50));
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
