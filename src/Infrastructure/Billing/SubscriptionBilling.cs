using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class SubscriptionBilling(PlanCatalog catalog, MaxioGateway gateway, BillingClaimStore store,
    BillingReferences references, ILogger<SubscriptionBilling> logger) : ISubscriptionBilling
{
    private sealed record Binding(int Id, SubscriptionDetails? Details = null, bool Created = false);

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) =>
        ExecuteAsync(catalog.ListAsync, ct);

    public Task<SubscriptionListResponse> ListMineAsync(BillingShopper shopper, CancellationToken ct) =>
        ExecuteAsync<SubscriptionListResponse>(async token =>
        {
            var reference = BillingReferences.Customer(shopper.Id);
            var id = await gateway.LookupCustomerAsync(reference, token);
            var customer = await store.FindAsync(reference, token);
            if (customer?.ProviderId is int bound && bound != id) throw new BillingException(BillingFailure.Conflict);
            var pending = await store.HasPendingAsync(shopper.Id, token);
            return id == null ? new([], pending, false) : await gateway.ListAsync(id.Value, shopper.Id, pending, token);
        }, ct);

    public Task<Enrollment> SubscribeAsync(BillingShopper shopper, string productHandle, CancellationToken ct) =>
        ExecuteAsync<Enrollment>(async deadline =>
        {
            // Leave five seconds of the request budget to settle an ambiguous create.
            using var work = CancellationTokenSource.CreateLinkedTokenSource(deadline);
            work.CancelAfter(TimeSpan.FromSeconds(25));
            var plan = await catalog.RequireOfferedAsync(productHandle, work.Token);
            var customer = await EnsureAsync(new BillingClaim
            {
                Destination = references.Destination, UserId = shopper.Id, Reference = BillingReferences.Customer(shopper.Id)
            }, shopper.Email, work.Token, deadline);
            var enrollment = await EnsureAsync(new BillingClaim
            {
                Destination = references.Destination, UserId = shopper.Id, CustomerId = customer.Id,
                ProductHandle = plan.Handle, Reference = references.Enrollment(shopper.Id, plan.Handle)
            }, null, work.Token, deadline);
            if (enrollment.Details!.State is "failed_to_create" or "expired" or "canceled")
                throw new BillingException(BillingFailure.Conflict);
            return new(enrollment.Details, enrollment.Created);
        }, ct, seconds: 30);

    private async Task<Binding> EnsureAsync(BillingClaim claim, string? email, CancellationToken work, CancellationToken deadline)
    {
        var prior = await store.FindAsync(claim.Reference, work);
        if (prior != null && prior.Phase != ClaimPhase.Confirmed)
            throw new BillingException(BillingFailure.Pending);
        var found = await LookupAsync(claim, false, work);
        if (prior != null)
        {
            if (found == null || prior.CustomerId != claim.CustomerId || prior.ProviderId != found.Id)
                throw new BillingException(BillingFailure.Conflict);
            return found;
        }
        if (!await store.TryClaimAsync(claim, work)) throw new BillingException(BillingFailure.Pending);

        try
        {
            found ??= await LookupAsync(claim, true, work);
            if (found == null && claim.CustomerId == null && (email == null || !new EmailAddressAttribute().IsValid(email)))
                throw new BillingException(BillingFailure.InvalidContact);
        }
        catch
        {
            await store.ChangeAsync(claim, null, deadline);
            throw;
        }
        if (found == null)
        {
            await store.ChangeAsync(claim, ClaimPhase.Dispatching, work);
            try
            {
                if (claim.CustomerId == null)
                    found = new(await gateway.CreateCustomerAsync(claim.Reference, email!, work));
                else
                {
                    var subscription = await gateway.CreateEnrollmentAsync(claim, work);
                    found = new(subscription.Id, subscription, true);
                }
            }
            catch (Exception e) when (e is SdkException or BillingException or OperationCanceledException)
            {
                found = await SettleAsync(claim, e, deadline);
            }
        }
        try
        {
            await store.ChangeAsync(claim, ClaimPhase.Confirmed, deadline, found.Id);
        }
        catch (Exception e) when (e is Microsoft.EntityFrameworkCore.DbUpdateException or System.Data.Common.DbException or OperationCanceledException)
        {
            // The earlier dispatch is durable. The worker will recover this result.
            logger.LogWarning("Billing confirmation deferred for attempt {Attempt}", claim.Attempt);
            throw new BillingException(BillingFailure.Pending);
        }
        return found;
    }

    private async Task<Binding?> LookupAsync(BillingClaim claim, bool checkList, CancellationToken ct)
    {
        if (claim.CustomerId == null)
            return await gateway.LookupCustomerAsync(claim.Reference, ct) is int id ? new(id) : null;

        var details = await gateway.LookupEnrollmentAsync(claim, ct);
        if (checkList)
        {
            var list = await gateway.ListAsync(claim.CustomerId.Value, claim.UserId, false, ct, claim);
            var match = list.Subscriptions.SingleOrDefault();
            if (match != null && details != null && details.Id != match.Id) throw new BillingException(BillingFailure.Conflict);
            details ??= match;
        }
        return details == null ? null : new(details.Id, details);
    }

    private async Task<Binding> SettleAsync(BillingClaim claim, Exception cause, CancellationToken ct)
    {
        logger.LogWarning("Verifying billing write after {Failure}, HTTP {Status}", cause.GetType().Name,
            (int?)(cause as ApiException)?.StatusCode);
        var refused = cause is AuthSchemeException || cause is ApiException api &&
            (int)api.StatusCode is >= 400 and < 500 and not 408;
        try
        {
            var match = await LookupAsync(claim, true, ct);
            if (match != null) return match;
        }
        catch (Exception e) when (e is SdkException or BillingException or OperationCanceledException)
        {
            if (!refused) throw new BillingException(BillingFailure.Pending);
        }
        if (!refused) throw new BillingException(BillingFailure.Pending);
        await store.ChangeAsync(claim, null, ct);
        throw Translate(cause);
    }

    // The worker is read-only at the provider. Never age a dispatched claim into a retry.
    public async Task ReconcileAsync(BillingClaim claim, CancellationToken ct)
    {
        if (claim.Phase == ClaimPhase.Claimed)
        {
            await store.ChangeAsync(claim, null, ct);
            return;
        }
        await store.ChangeAsync(claim, ClaimPhase.Dispatching, ct);
        var match = await ExecuteAsync(token => LookupAsync(claim, true, token), ct);
        if (match != null) await store.ChangeAsync(claim, ClaimPhase.Confirmed, ct, match.Id);
        else if (claim.StartedAt < DateTimeOffset.UtcNow.AddHours(-1))
            logger.LogError("Billing write {Attempt} remains unresolved after one hour", claim.Attempt);
    }

    private async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct, int seconds = 15)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await operation(deadline.Token); }
        catch (SdkException e)
        {
            logger.LogWarning("Billing request error {Failure}, HTTP {Status}", e.GetType().Name, (int?)(e as ApiException)?.StatusCode);
            throw Translate(e);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
    }

    private static BillingException Translate(Exception e) => new(e switch
    {
        ApiException<CreateCustomerError> c when c.Error.TryGetCustomerErrorResponseModel(out _) => BillingFailure.Rejected,
        ApiException<CreateSubscriptionError> s when s.Error.TryGetErrorListResponseModel(out _) => BillingFailure.Rejected,
        ApiException a when (int)a.StatusCode is 400 or 422 => BillingFailure.Rejected,
        ApiException a when (int)a.StatusCode == 409 => BillingFailure.Conflict,
        SdkTimeoutException => BillingFailure.Timeout,
        ApiException a when (int)a.StatusCode is 401 or 403 or 429 or >= 500 => BillingFailure.Unavailable,
        ApiException => BillingFailure.InvalidResponse,
        _ => BillingFailure.Unavailable
    });
}
