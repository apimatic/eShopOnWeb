using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(MaxioGateway gateway, BillingClaims claims, IHostEnvironment environment,
    IOptions<MaxioSettings> settings, ILogger<SubscriptionBilling> logger)
{
    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct) =>
        (await gateway.GetOfferedPlansAsync(ct)).Offers;

    public async Task<SubscribeResponse> EnrollAsync(ApplicationUser user, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 128 || handle != handle.Trim())
            throw new BillingException(400, "A valid planHandle is required.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "An account email is required to subscribe.");

        var (offers, site) = await gateway.GetOfferedPlansAsync(ct);
        if (offers.IsTruncated)
            throw new BillingException(503, "The billing catalog could not be fully checked.");
        if (!offers.Plans.Any(p => p.Handle == handle))
            throw new BillingException(422, "That plan is not available for enrollment.");
        if (environment.IsDevelopment() && (site.Test != true ||
                !string.Equals(site.Subdomain, settings.Value.Subdomain, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(503, "Development enrollment requires the configured Maxio sandbox site.");

        var payment = MaxioGateway.PaymentMethod(site);
        var customer = await EnsureCustomerAsync(user, ct);
        if (customer is null)
            return new("customerPending", handle, null);

        var candidate = claims.Create(user.Id, handle, customer.Value);
        var existing = await gateway.FindSubscriptionAsync(candidate.Reference, customer.Value, handle, ct);
        if (existing is not null)
        {
            await RecordExistingAsync(candidate.Reference, existing.Id, ct);
            return new("existing", handle, existing);
        }
        if (!await claims.TryInsertAsync(candidate, ct))
            return Pending(handle);

        return await DispatchEnrollmentAsync(candidate, customer.Value, handle, payment, ct);
    }

    public async Task<MySubscriptionsResponse> ListMySubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await gateway.FindCustomerAsync(claims.Create(userId).Reference, ct);
        var subscriptions = customer is { } id ? await gateway.ListSubscriptionsAsync(id, ct) : [];
        var pending = await claims.PendingPlansAsync(userId, ct);
        return new(subscriptions, pending);
    }

    private async Task<int?> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var candidate = claims.Create(user.Id);
        var existing = await gateway.FindCustomerAsync(candidate.Reference, ct);
        if (existing is { } id)
        {
            await RecordExistingAsync(candidate.Reference, id, ct);
            return id;
        }
        if (!await claims.TryInsertAsync(candidate, ct))
            return null;

        try
        {
            var created = await gateway.CreateCustomerAsync(candidate.Reference, user.Email!, ct);
            await claims.ResolveAsync(candidate, created, ct);
            return created;
        }
        catch (Exception error) when (IsProviderOutcome(error, ct))
        {
            return await RecoverAsync(candidate, "create customer", error,
                () => gateway.FindCustomerAsync(candidate.Reference, ct), id => id, ct);
        }
    }

    private async Task<SubscribeResponse> DispatchEnrollmentAsync(BillingClaim candidate, int customerId, string handle,
        CollectionMethod payment, CancellationToken ct)
    {
        try
        {
            var enrollment = await gateway.CreateSubscriptionAsync(candidate.Reference, customerId, handle, payment, ct);
            await claims.ResolveAsync(candidate, enrollment.Id, ct);
            return new("created", handle, enrollment);
        }
        catch (Exception error) when (IsProviderOutcome(error, ct))
        {
            var recovered = await RecoverAsync(candidate, "enroll", error,
                () => gateway.FindSubscriptionAsync(candidate.Reference, customerId, handle, ct), result => result?.Id, ct);
            return recovered is null ? Pending(handle) : new("existing", handle, recovered);
        }
    }

    private async Task<T> RecoverAsync<T>(BillingClaim claim, string operation, Exception error,
        Func<Task<T>> readBack, Func<T, int?> getId, CancellationToken ct)
    {
        var failure = gateway.Translate(operation, error);
        if (!ct.IsCancellationRequested)
        {
            T result = default!;
            var readSucceeded = false;
            try
            {
                result = await readBack();
                readSucceeded = true;
            }
            catch (BillingException) { /* Inconclusive: the durable claim remains for the worker. */ }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }

            if (!ct.IsCancellationRequested && readSucceeded)
            {
                if (getId(result) is { } id)
                {
                    await claims.ResolveAsync(claim, id, ct);
                    return result;
                }
                if (MaxioGateway.IsDefiniteRefusal(error, claim.PlanHandle is null))
                {
                    await claims.ReleaseAsync(claim, ct);
                    throw failure;
                }
            }
        }
        logger.LogWarning("Maxio {Operation} is pending reconciliation", operation);
        return default!;
    }

    public async Task ReconcileAsync(BillingClaim claim, CancellationToken ct)
    {
        int? id = null;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                id = claim.PlanHandle is { } plan && claim.CustomerId is { } customerId
                    ? (await gateway.FindSubscriptionAsync(claim.Reference, customerId, plan, budget.Token))?.Id
                    : await gateway.FindCustomerAsync(claim.Reference, budget.Token);
            }
            catch (BillingException) { /* Schedule a new read, not a new write. */ }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        await claims.ResolveAsync(claim, id, ct);
    }

    private async Task RecordExistingAsync(string reference, int id, CancellationToken ct)
    {
        if (await claims.FindAsync(reference, ct) is { ResourceId: null } claim)
            await claims.ResolveAsync(claim, id, ct);
    }

    private static bool IsProviderOutcome(Exception error, CancellationToken ct) =>
        error is SdkException or BillingException || (error is OperationCanceledException && ct.IsCancellationRequested);

    private static SubscribeResponse Pending(string handle) => new("pending", handle, null);
}
