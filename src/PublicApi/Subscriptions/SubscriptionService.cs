using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string ProductHandle, string FirstName, string LastName, string? CollectionMethod = null);
public sealed class BillingConflictException : Exception { }
public record SubscribeResult(bool Pending, SubscriptionView? Subscription);
public record MySubscriptionsResponse(bool CustomerPending, System.Collections.Generic.IReadOnlyList<SubscriptionView> Subscriptions);

/// <summary>Claims are committed before outbound writes; a pending claim is never automatically resent.</summary>
public sealed class SubscriptionService(BillingClaimStore store, MaxioGateway gateway, ILogger<SubscriptionService> logger)
{
    private static string CustomerKey(string userId) => "customer:" + userId;
    private static string SubscriptionKey(string userId, string handle) => "subscription:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\n" + handle)));
    private static string Reference(string key) => "eshop-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    public Task<SubscriptionPlansResponse> PlansAsync(CancellationToken ct) => gateway.PlansAsync(ct);

    public async Task<SubscribeResult> SubscribeAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255 ||
            string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Length > 100 ||
            string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Length > 100 ||
            string.IsNullOrWhiteSpace(user.Email))
            throw new ArgumentException("A valid plan, first name, last name and account email are required.");
        var collectionMethod = request.CollectionMethod ?? "remittance";
        if (collectionMethod is not ("remittance" or "invoice")) throw new ArgumentException("Unsupported collection method.");
        var plans = await gateway.PlansAsync(ct);
        if (plans.IsPartial) throw new InvalidOperationException("The plan catalog is incomplete; enrollment is unavailable.");
        if (!plans.Plans.Any(p => p.Handle == request.ProductHandle)) throw new ArgumentException("The selected plan is not available.");

        var customer = await EnsureCustomerAsync(user, request, ct);
        if (customer?.ProviderId is not int customerId) return new SubscribeResult(true, null);
        var id = SubscriptionKey(user.Id, request.ProductHandle);
        var claim = new BillingClaim
        {
            Id = id, UserId = user.Id, Kind = "Subscription", Reference = Reference(id),
            ProductHandle = request.ProductHandle, CustomerId = customerId, CollectionMethod = collectionMethod,
            State = "Pending", CreatedAt = DateTimeOffset.UtcNow
        };
        if (!await store.TryCreateAsync(claim, ct))
        {
            claim = await store.GetAsync(id, ct);
            if (claim == null) return new SubscribeResult(true, null);
            if (claim.CollectionMethod != collectionMethod) throw new BillingConflictException();
            var existing = await gateway.FindSubscriptionAsync(claim.Reference, ct);
            if (MaxioGateway.IsSubscriptionMatch(existing, claim.Reference, customerId, request.ProductHandle))
            {
                await store.CompleteAsync(id, claim.AttemptId,existing!.Id!.Value, ct);
                return new SubscribeResult(false, MaxioGateway.ToView(existing));
            }
            return new SubscribeResult(true, null);
        }

        // The durable claim already exists. Even cancellation or a malformed 2xx leaves it pending.
        try
        {
            var subscription = await gateway.CreateSubscriptionAsync(claim.Reference, customerId, request.ProductHandle, collectionMethod, ct);
            if (!MaxioGateway.IsSubscriptionMatch(subscription, claim.Reference, customerId, request.ProductHandle))
            {
                logger.LogWarning("A subscription response could not be verified; claim remains pending.");
                return new SubscribeResult(true, null);
            }
            await store.CompleteAsync(id, claim.AttemptId,subscription!.Id!.Value, ct);
            return new SubscribeResult(false, MaxioGateway.ToView(subscription));
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Provider explicitly rejected creation; no subscription was accepted.
            await store.DeleteAsync(id, claim.AttemptId, ct);
            throw;
        }
    }

    private async Task<BillingClaim?> EnsureCustomerAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        var id = CustomerKey(user.Id);
        var claim = new BillingClaim { Id = id, UserId = user.Id, Kind = "Customer", Reference = Reference(id), State = "Pending", CreatedAt = DateTimeOffset.UtcNow };
        if (!await store.TryCreateAsync(claim, ct))
        {
            claim = await store.GetAsync(id, ct);
            if (claim == null || claim.ProviderId != null) return claim;
            var found = await gateway.FindCustomerAsync(claim.Reference, ct);
            if (MaxioGateway.IsCustomerMatch(found, claim.Reference))
            {
                await store.CompleteAsync(id, claim.AttemptId,found!.Id!.Value, ct);
                return await store.GetAsync(id, ct);
            }
            return null;
        }

        // An existing provider customer can be recovered by its stable reference before any create.
        var previous = await gateway.FindCustomerAsync(claim.Reference, ct);
        if (MaxioGateway.IsCustomerMatch(previous, claim.Reference))
        {
            await store.CompleteAsync(id, claim.AttemptId,previous!.Id!.Value, ct);
            return await store.GetAsync(id, ct);
        }
        if (previous != null) throw new InvalidOperationException("The provider customer could not be verified.");

        try
        {
            var customer = await gateway.CreateCustomerAsync(claim.Reference, request.FirstName.Trim(), request.LastName.Trim(), user.Email!, ct);
            if (!MaxioGateway.IsCustomerMatch(customer, claim.Reference))
            {
                logger.LogWarning("A customer response could not be verified; claim remains pending.");
                return null;
            }
            await store.CompleteAsync(id, claim.AttemptId,customer.Id!.Value, ct);
            return await store.GetAsync(id, ct);
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await store.DeleteAsync(id, claim.AttemptId, ct);
            throw;
        }
    }

    public async Task<MySubscriptionsResponse> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var claim = await store.GetAsync(CustomerKey(user.Id), ct);
        if (claim == null) return new MySubscriptionsResponse(false, Array.Empty<SubscriptionView>());
        if (claim.ProviderId is not int id) return new MySubscriptionsResponse(true, Array.Empty<SubscriptionView>());
        return new MySubscriptionsResponse(false, await gateway.CustomerSubscriptionsAsync(id, ct));
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        foreach (var claim in await store.PendingAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Move this claim to the back before the read, even if the budget expires.
                await store.TouchReconciledAsync(claim.Id, claim.AttemptId, ct);
                if (claim.Kind == "Customer")
                {
                    var customer = await gateway.FindCustomerAsync(claim.Reference, ct);
                    if (MaxioGateway.IsCustomerMatch(customer, claim.Reference))
                        await store.CompleteAsync(claim.Id, claim.AttemptId,customer!.Id!.Value, ct);
                }
                else if (claim.Kind == "Subscription" && claim.CustomerId is int customerId && claim.ProductHandle != null)
                {
                    var subscription = await gateway.FindSubscriptionAsync(claim.Reference, ct);
                    if (MaxioGateway.IsSubscriptionMatch(subscription, claim.Reference, customerId, claim.ProductHandle))
                        await store.CompleteAsync(claim.Id, claim.AttemptId,subscription!.Id!.Value, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Could not reconcile a pending {Kind} claim; it will remain pending.", claim.Kind);
            }
        }
    }
}
