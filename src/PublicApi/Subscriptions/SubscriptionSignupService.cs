using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record SignupResult(BillingSubscription? Subscription, bool Created);

internal sealed class SubscriptionSignupService(MaxioBillingGateway gateway, BillingClaimStore store,
    IHostApplicationLifetime lifetime, ILogger<SubscriptionSignupService> logger)
{
    public Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken ct) => BoundedAsync(async token =>
    {
        var site = await gateway.ReadSiteAsync(token);
        var plans = await gateway.ReadPlansAsync(site, token);
        return new SubscriptionPlansResponse(plans.Items, plans.IsComplete);
    }, ct);

    public Task<MySubscriptionsResponse> GetSubscriptionsAsync(string shopperId, CancellationToken ct) => BoundedAsync(async token =>
    {
        var site = await gateway.ReadSiteAsync(token);
        var customerId = await gateway.FindCustomerAsync(CustomerReference(site, shopperId), token);
        if (customerId == null) return new MySubscriptionsResponse([], true);
        var page = await gateway.ReadSubscriptionsAsync(customerId.Value, token);
        return new MySubscriptionsResponse(page.Items.Select(item => item.Value).ToArray(), page.IsComplete);
    }, ct);

    public Task<SignupResult> SubscribeAsync(ApplicationUser shopper, SubscribeRequest request, CancellationToken ct) =>
        BoundedAsync(async token =>
        {
            var site = await gateway.ReadSiteAsync(token);
            var plan = await RequireOfferedPlanAsync(site, request.PlanHandle, token);
            var customerRef = CustomerReference(site, shopper.Id);
            var customerId = await EnsureCustomerAsync(customerRef, shopper, request, token);
            if (customerId == null) return new SignupResult(null, false);

            var reference = Reference("eshop-sub-v1", customerRef, plan.PlanHandle);
            async Task<RemoteSubscription?> ReadExisting(CancellationToken readToken) =>
                await FindExistingSubscriptionAsync(customerId.Value, plan.PlanHandle, reference, readToken);

            var existing = await ReadExisting(token);
            if (existing != null)
            {
                var confirmation = Confirm(existing, false);
                if (confirmation.Subscription != null)
                    await store.RecordIfReservedAsync(reference, existing.Value.Id, token);
                return confirmation;
            }
            var (resolved, created) = await CreateOnceAsync(reference,
                t => gateway.CreateSubscriptionAsync(site, customerId.Value, plan.PlanHandle, reference, t),
                ReadExisting, subscription => subscription.Value.Id, token);
            return resolved == null ? new SignupResult(null, false) : Confirm(resolved, created);
        }, ct, seconds: 18);

    private static SignupResult Confirm(RemoteSubscription remote, bool created) => remote.Value.State switch
    {
        null or "pending" or "assessing" => new SignupResult(null, false),
        "failed_to_create" => throw new BillingException(422, "The billing provider declined the subscription."),
        _ => new SignupResult(remote.Value, created)
    };

    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(BillingSite site, string planHandle, CancellationToken ct)
    {
        var plans = await gateway.ReadPlansAsync(site, ct);
        return plans.Items.FirstOrDefault(p => p.PlanHandle == planHandle) ?? throw (plans.IsComplete
            ? new BillingException(400, "The requested subscription plan is not offered.")
            : BillingException.Unavailable("The billing catalog could not be fully verified."));
    }

    private async Task<int?> EnsureCustomerAsync(string reference, ApplicationUser shopper, SubscribeRequest request, CancellationToken ct)
    {
        var customerId = await gateway.FindCustomerAsync(reference, ct);
        if (customerId != null)
        {
            await store.RecordIfReservedAsync(reference, customerId.Value, ct);
            return customerId;
        }
        if (string.IsNullOrWhiteSpace(shopper.Email)) throw new BillingException(422, "The shopper account needs an email address.");

        async Task<CustomerMatch?> ReadExisting(CancellationToken token) =>
            await gateway.FindCustomerAsync(reference, token) is { } id ? new CustomerMatch(id) : null;
        var (resolved, _) = await CreateOnceAsync(reference,
            async token => new CustomerMatch(await gateway.CreateCustomerAsync(reference, shopper.Email,
                NameOrDefault(request.FirstName, "eShop"), NameOrDefault(request.LastName, "Shopper"), token)),
            ReadExisting, customer => customer.Id, ct);
        return resolved?.Id;
    }

    private async Task<RemoteSubscription?> FindExistingSubscriptionAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        var found = await gateway.FindSubscriptionAsync(customerId, reference, ct);
        if (found != null) return found.Value.PlanHandle == handle ? found : throw BillingException.InvalidResponse();
        var page = await gateway.ReadSubscriptionsAsync(customerId, ct);
        if (!page.IsComplete || page.Items.Any(item => string.IsNullOrWhiteSpace(item.Value.PlanHandle)))
            throw BillingException.Unavailable("Existing subscriptions could not be fully verified.");
        var matches = page.Items.Where(item => item.Value.PlanHandle == handle).Take(2).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1 || (!string.IsNullOrEmpty(matches[0].Reference) && matches[0].Reference != reference))
            throw BillingException.InvalidResponse();
        return matches[0];
    }

    private async Task<(T? Result, bool Created)> CreateOnceAsync<T>(string key, Func<CancellationToken, Task<T>> create,
        Func<CancellationToken, Task<T?>> lookup, Func<T, int> getId, CancellationToken ct) where T : class
    {
        var claim = await store.TryAcquireAsync(key, ct);
        if (claim == null)
        {
            // Another caller owns the write. Only re-read Maxio, never resend.
            var existing = await lookup(ct);
            return (existing, false);
        }

        T result;
        try { result = await create(ct); }
        catch (BillingException ex) when (ex.DefiniteRefusal)
        {
            using var release = RecoveryBudget();
            await store.ReleaseAsync(claim, release.Token);
            throw;
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            // The provider may already have committed, even if the inbound HTTP request was canceled.
            using var recovery = RecoveryBudget();
            try
            {
                var existing = await lookup(recovery.Token);
                if (existing != null)
                {
                    await RecordAsync(existing, recovery.Token);
                    logger.LogInformation("A Maxio billing write was confirmed by reconciliation");
                    return (existing, false);
                }
            }
            catch (Exception readError) when (readError is BillingException or OperationCanceledException)
            {
                // Leave the durable claim in place for subsequent read-only reconciliation.
            }
            logger.LogWarning("A Maxio billing write is pending confirmation");
            return (null, false);
        }

        using var complete = RecoveryBudget();
        await RecordAsync(result, complete.Token);
        return (result, true);

        async Task RecordAsync(T confirmed, CancellationToken token)
        {
            try { await store.CompleteAsync(claim, getId(confirmed), token); }
            catch (Exception e) when (e is DbUpdateException or OperationCanceledException)
            {
                // The initial reservation survives, and Maxio has already confirmed the result.
                logger.LogError("The Maxio write was confirmed, but recording its ID on the local claim failed");
            }
        }
    }

    private CancellationTokenSource RecoveryBudget()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        source.CancelAfter(TimeSpan.FromSeconds(6));
        return source;
    }

    private static async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct, int seconds = 10)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await action(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw BillingException.TimedOut(); }
    }

    private static string NameOrDefault(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();

    private static string CustomerReference(BillingSite site, string shopperId) =>
        Reference("eshop-cust-v1", site.Id.ToString(CultureInfo.InvariantCulture), shopperId);

    private static string Reference(string kind, params string[] parts) =>
        $"{kind}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts)))).ToLowerInvariant()}";

    private sealed record CustomerMatch(int Id);
}
