using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribe orchestration. Order for the write: validate plan against Maxio's listing -> CLAIM (insert row, primary key
/// (UserId, PlanHandle)) -> ensure customer -> create subscription -> record result.
/// </summary>
public class SubscriptionService
{
    private readonly SubscriptionContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioBillingGateway _maxio;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(SubscriptionContext db, UserManager<ApplicationUser> users, MaxioBillingGateway maxio, ILogger<SubscriptionService> logger)
    {
        _db = db;
        _users = users;
        _maxio = maxio;
        _logger = logger;
    }

    public Task<PlanList> ListPlansAsync(CancellationToken ct) => _maxio.ListPlansAsync(ct);

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        string? userName, string? planHandle, string? firstName, string? lastName, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionException(400, "planHandle is required.");
        }
        planHandle = planHandle.Trim();

        // Cross-operation invariant: only plans the family's listing offers may be subscribed to (read fresh, before any write).
        var plans = await _maxio.ListPlansAsync(ct);
        if (!plans.Plans.Any(p => p.Handle == planHandle))
        {
            if (plans.Truncated) throw new SubscriptionException(503, "Plan list is incomplete; try again later.");
            throw new SubscriptionException(400, $"Unknown plan '{planHandle}'.");
        }

        var reference = $"eshop-sub-{user.Id}-{planHandle}";
        var row = new UserSubscription { UserId = user.Id, PlanHandle = planHandle, SubscriptionReference = reference };

        // CLAIM: the store refuses a second (UserId, PlanHandle) row before any Maxio write happens.
        _db.UserSubscriptions.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            _db.Entry(row).State = EntityState.Detached;
            _logger.LogInformation("Subscribe claim for user {UserId} plan {Plan} already exists", user.Id, planHandle);
            return await HandleExistingClaimAsync(user.Id, planHandle, reference, ct);
        }

        try
        {
            var email = user.Email ?? user.UserName ?? throw new SubscriptionException(400, "The user has no email address.");
            var first = string.IsNullOrWhiteSpace(firstName) ? email.Split('@')[0] : firstName.Trim();
            var last = string.IsNullOrWhiteSpace(lastName) ? (user.UserName ?? email) : lastName.Trim();

            var customerId = await _maxio.EnsureCustomerAsync(user.Id, email, first, last, ct);
            row.MaxioCustomerId = customerId;

            var dto = await _maxio.CreateSubscriptionAsync(planHandle, customerId, reference, ct);

            row.MaxioSubscriptionId = dto.MaxioSubscriptionId;
            row.Status = UserSubscription.StatusActive;
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("User {UserId} subscribed to {Plan}: maxio customer {CustomerId}, subscription {SubscriptionId}",
                user.Id, planHandle, customerId, dto.MaxioSubscriptionId);
            return (dto, true);
        }
        catch (MaxioBillingGateway.UnknownOutcomeException ex)
        {
            // Claim stays Pending: a later Subscribe/GET reconciles it by Maxio subscription reference.
            _logger.LogError(ex, "Subscribe outcome unknown for {Reference}; claim kept as Pending", reference);
            throw new SubscriptionException(503, "The subscription request outcome is unknown; retry shortly to confirm it.", ex);
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(row);
            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string? userName, CancellationToken ct)
    {
        var user = await RequireUserAsync(userName);
        var rows = await _db.UserSubscriptions.AsNoTracking().Where(s => s.UserId == user.Id).OrderBy(s => s.CreatedUtc).ToListAsync(ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MaxioBillingGateway.Budget);
        var result = new List<SubscriptionDto>();
        foreach (var r in rows)
        {
            result.Add(await ReadLiveOrStoredAsync(r, cts.Token));
        }
        return result;
    }

    private async Task<(SubscriptionDto, bool)> HandleExistingClaimAsync(string userId, string planHandle, string reference, CancellationToken ct)
    {
        var existing = await _db.UserSubscriptions.FirstOrDefaultAsync(s => s.UserId == userId && s.PlanHandle == planHandle, ct);
        if (existing == null)
        {
            throw new SubscriptionException(409, "A concurrent subscription request is in progress.");
        }

        if (existing.Status == UserSubscription.StatusPending)
        {
            // Settle a previously unknown outcome by looking the subscription up by the reference we sent.
            var found = await _maxio.FindByReferenceAsync(reference, planHandle, ct);
            if (found == null)
            {
                throw new SubscriptionException(409, "A subscription request for this plan is already in progress.");
            }
            existing.MaxioSubscriptionId = found.MaxioSubscriptionId;
            existing.Status = UserSubscription.StatusActive;
            await _db.SaveChangesAsync(CancellationToken.None);
            return (found, false);
        }

        return (await ReadLiveOrStoredAsync(existing, ct), false);
    }

    private async Task<SubscriptionDto> ReadLiveOrStoredAsync(UserSubscription r, CancellationToken ct)
    {
        if (r.MaxioSubscriptionId is int id)
        {
            try
            {
                return await _maxio.ReadSubscriptionAsync(id, r.PlanHandle, r.SubscriptionReference, ct);
            }
            catch (SubscriptionException ex)
            {
                _logger.LogWarning(ex, "Live read of subscription {Id} failed; returning stored data", id);
            }
        }
        return new SubscriptionDto
        {
            PlanHandle = r.PlanHandle,
            State = r.Status,
            MaxioSubscriptionId = r.MaxioSubscriptionId,
            Reference = r.SubscriptionReference,
            LiveStateAvailable = false,
        };
    }

    private async Task ReleaseClaimAsync(UserSubscription row)
    {
        try
        {
            _db.UserSubscriptions.Remove(row);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release subscription claim for {UserId}/{Plan}", row.UserId, row.PlanHandle);
        }
    }

    private async Task<ApplicationUser> RequireUserAsync(string? userName)
    {
        var user = string.IsNullOrEmpty(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }
}
