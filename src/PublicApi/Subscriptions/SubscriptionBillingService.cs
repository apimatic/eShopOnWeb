using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates the subscription use cases. Maxio is the system of record; the only thing stored locally is the
/// per-shopper claim that serialises writes.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Upper bound for all billing calls made while serving one request.</summary>
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    /// <summary>How long a second request (a double-click) waits for the first one to finish.</summary>
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ClaimPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>How long an unconfirmed create is given to show up before another one may be sent.</summary>
    private static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(60);

    private readonly MaxioGateway _maxio;
    private readonly ISubscriptionClaimStore _claims;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(MaxioGateway maxio,
        ISubscriptionClaimStore claims,
        TimeProvider timeProvider,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(async (reads, _) => await ReadPlansAsync(reads), cancellationToken);

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken) =>
        WithinBudgetAsync<IReadOnlyList<SubscriptionDto>>(async (reads, _) =>
        {
            var customerId = await _maxio.FindCustomerIdAsync(shopper.Reference, reads);
            if (customerId is null)
            {
                return Array.Empty<SubscriptionDto>();
            }

            var subscriptions = await _maxio.ListSubscriptionsAsync(customerId.Value, reads);
            return subscriptions
                .OrderByDescending(s => s.CreatedAt)
                .Select(ToDto)
                .ToList();
        }, cancellationToken);

    public Task<SubscribeOutcome> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken cancellationToken) =>
        WithinBudgetAsync(async (reads, writes) =>
        {
            // Only a plan the configured family offers can be subscribed to.
            var plans = await ReadPlansAsync(reads);
            if (!plans.Plans.Any(p => p.ProductHandle == productHandle))
            {
                throw plans.IsTruncated
                    ? new BillingException(StatusCodes.Status502BadGateway, "The plan could not be verified against the plan list.")
                    : new BillingException(StatusCodes.Status404NotFound, $"There is no subscription plan '{productHandle}'.");
            }

            var claim = await AcquireClaimAsync(shopper.Reference, reads);
            var outcomeUnknown = false;
            try
            {
                return await SubscribeUnderClaimAsync(shopper, productHandle, claim, reads, writes);
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                outcomeUnknown = true;
                throw;
            }
            finally
            {
                await ReleaseAsync(claim, outcomeUnknown);
            }
        }, cancellationToken);

    private async Task<SubscribeOutcome> SubscribeUnderClaimAsync(Shopper shopper, string productHandle,
        SubscriptionClaim claim, CancellationToken reads, CancellationToken writes)
    {
        await SettlePendingCreateAsync(claim, reads);

        var customerId = await _maxio.FindCustomerIdAsync(shopper.Reference, reads)
            ?? await CreateCustomerAsync(shopper, writes);

        var subscriptions = await _maxio.ListSubscriptionsAsync(customerId, reads);
        var forThisPlan = subscriptions.Where(s => s.Product?.Handle == productHandle).ToList();

        var existing = forThisPlan.FirstOrDefault(IsLive);
        if (existing is not null)
        {
            return new SubscribeOutcome(ToDto(existing), AlreadySubscribed: true);
        }

        // Deterministic, so that a create with an unknown outcome can be looked up again.
        var reference = $"{shopper.Reference}:{productHandle}:{forThisPlan.Count}";

        claim.BeginSubscriptionCreate(reference, _timeProvider.GetUtcNow());
        await _claims.SaveAsync(claim, writes);

        Subscription created;
        try
        {
            created = await _maxio.CreateSubscriptionAsync(customerId, productHandle, reference, writes);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var found = await ReconcileAsync(ct => _maxio.FindSubscriptionAsync(reference, ct));
            if (found is null)
            {
                throw; // The claim keeps the reference, and the next attempt looks it up before creating anything.
            }

            created = found;
        }
        catch (BillingException)
        {
            claim.ConfirmOutcome(_timeProvider.GetUtcNow()); // Refused: nothing was created.
            throw;
        }

        claim.ConfirmOutcome(_timeProvider.GetUtcNow());
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} on plan {ProductHandle} for customer {CustomerId}",
            created.Id, productHandle, customerId);

        return new SubscribeOutcome(ToDto(created), AlreadySubscribed: false);
    }

    /// <summary>Resolves a create left unconfirmed by an earlier attempt before anything new is sent.</summary>
    private async Task SettlePendingCreateAsync(SubscriptionClaim claim, CancellationToken reads)
    {
        if (claim.PendingSubscriptionReference is not { } reference)
        {
            return;
        }

        var found = await _maxio.FindSubscriptionAsync(reference, reads);
        if (found is null && _timeProvider.GetUtcNow() - claim.PendingSince < PendingGrace)
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                "Your previous subscription request is still being confirmed. Try again in a minute.");
        }

        claim.ConfirmOutcome(_timeProvider.GetUtcNow());
    }

    private async Task<int> CreateCustomerAsync(Shopper shopper, CancellationToken writes)
    {
        try
        {
            return await _maxio.CreateCustomerAsync(shopper.Reference, shopper.Email, shopper.FirstName, shopper.LastName, writes);
        }
        // Unconfirmed, or refused because the reference is already taken: see what Maxio actually holds.
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            var existing = await ReconcileAsync(ct => _maxio.FindCustomerIdAsync(shopper.Reference, ct));
            if (existing is null)
            {
                throw;
            }

            return existing.Value;
        }
    }

    /// <summary>
    /// Re-reads provider state after a failed write, on its own time budget. Returns default when nothing is found
    /// or the read fails too, in which case the original failure stands.
    /// </summary>
    private async Task<T?> ReconcileAsync<T>(Func<CancellationToken, Task<T?>> read)
    {
        using var budget = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await read(budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not reconcile a failed billing write");
            return default;
        }
    }

    private async Task<SubscriptionClaim> AcquireClaimAsync(string userReference, CancellationToken cancellationToken)
    {
        var giveUpAt = _timeProvider.GetUtcNow() + ClaimWait;
        while (true)
        {
            var claim = await _claims.TryAcquireAsync(userReference, cancellationToken);
            if (claim is not null)
            {
                return claim;
            }

            if (_timeProvider.GetUtcNow() >= giveUpAt)
            {
                throw new DuplicateException("A subscription request for your account is already being processed.");
            }

            await Task.Delay(ClaimPoll, cancellationToken);
        }
    }

    private async Task ReleaseAsync(SubscriptionClaim claim, bool outcomeUnknown)
    {
        claim.Release(outcomeUnknown, _timeProvider.GetUtcNow());
        try
        {
            await _claims.SaveAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Must not replace the result of the request. The claim is treated as abandoned after a while.
            _logger.LogError(ex, "Could not release a subscription claim");
        }
    }

    private async Task<SubscriptionPlanList> ReadPlansAsync(CancellationToken cancellationToken)
    {
        var (products, isTruncated) = await _maxio.ListProductsAsync(cancellationToken);

        var plans = products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .Select(p => new SubscriptionPlanDto
            {
                ProductHandle = p.Handle!,
                Name = p.Name,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit?.Value
            })
            .ToList();

        return new SubscriptionPlanList(plans, isTruncated);
    }

    /// <summary>
    /// Runs a use case under the request's time budget. Reads also stop when the caller goes away; writes do not,
    /// so that a disconnect cannot leave a create half done.
    /// </summary>
    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, CancellationToken, Task<T>> useCase,
        CancellationToken cancellationToken)
    {
        using var writes = new CancellationTokenSource(RequestBudget);
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(writes.Token, cancellationToken);
        try
        {
            return await useCase(reads.Token, writes.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable,
                "The billing provider took too long to answer. Try again shortly.", ex);
        }
    }

    private static bool IsLive(Subscription subscription) =>
        subscription.State != SubscriptionState.Canceled
        && subscription.State != SubscriptionState.Expired
        && subscription.State != SubscriptionState.FailedToCreate
        && subscription.State != SubscriptionState.TrialEnded;

    private static SubscriptionDto ToDto(Subscription subscription) => new()
    {
        SubscriptionId = subscription.Id,
        ProductHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit?.Value,
        State = subscription.State?.Value,
        // Maxio keeps dates on ended subscriptions; nothing will be billed on them.
        NextBillingAt = IsLive(subscription) ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null
    };
}
