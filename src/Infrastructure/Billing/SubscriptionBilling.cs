using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class SubscriptionBilling(MaxioGateway gateway, BillingClaimStore claims, MaxioSettings settings,
    ILogger<SubscriptionBilling> logger)
{
    private const string IntentPrefix = "eshop-i-";
    private const string SubscriptionPrefix = "eshop-s-";
    private readonly string _scope = Key(settings.Subdomain.ToLowerInvariant(), settings.ProductFamilyHandle);
    private static string Key(params string[] parts) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts)))).ToLowerInvariant();
    private string CustomerReference(string userId) => "eshop-c-" + Key(settings.Subdomain.ToLowerInvariant(), userId);
    private string SubscriptionReference(string customer, string handle) =>
        SubscriptionPrefix + Key(customer, settings.ProductFamilyHandle, handle);

    public async Task<SubscriptionPlans> GetPlansAsync(bool sandboxOnly, CancellationToken ct) =>
        await gateway.GetOfferedPlansAsync(await gateway.ReadSiteAsync(sandboxOnly, ct), ct);

    public async Task<SignupResult> SubscribeAsync(string userId, string? email, string handle, bool sandboxOnly, CancellationToken ct)
    {
        var site = await gateway.ReadSiteAsync(sandboxOnly, ct);
        var catalog = await gateway.GetOfferedPlansAsync(site, ct);
        if (catalog.IsTruncated)
            throw new BillingException(503, "plan_catalog_incomplete", "The plan catalog is temporarily unavailable.");
        var plan = catalog.Plans.SingleOrDefault(p => p.Handle == handle) ??
            throw new BillingException(404, "plan_not_offered", "The requested plan is not available.");
        var collection = CollectionFor(site);
        var customerReference = CustomerReference(userId);
        var reference = SubscriptionReference(customerReference, plan.Handle);
        var intent = NewClaim(IntentPrefix + reference.Substring(SubscriptionPrefix.Length), customerReference, plan.Handle);
        await claims.TryClaimAsync(intent, ct);
        try
        {
            var customer = await EnsureCustomerAsync(customerReference, email, ct);
            if (customer == null) return new(null, false);
            var result = await EnrollAsync(customerReference, customer, plan, collection, ct);
            if (result.Subscription != null)
                await claims.CompleteAsync(intent.Reference, result.Subscription.Id, ct);
            return result;
        }
        catch (BillingException ex) when (ex.Status == 422)
        {
            await claims.RemovePendingAsync(intent.Reference, ct);
            throw;
        }
    }

    private static CollectionMethod CollectionFor(Site site) => site.RelationshipInvoicingEnabled switch
    {
        true => CollectionMethod.Remittance,
        false => CollectionMethod.Invoice,
        null => throw new BillingException(502, "billing_configuration_unknown", "Billing did not identify its invoicing architecture.")
    };

    private async Task<SignupResult> EnrollAsync(string customerReference, Customer customer,
        SubscriptionPlan plan, CollectionMethod collection, CancellationToken ct)
    {
        int customerId = customer.Id!.Value;
        string reference = SubscriptionReference(customerReference, plan.Handle);
        async Task<SubscriptionDetails?> FindAsync(CancellationToken token)
        {
            var found = await gateway.FindSubscriptionAsync(reference, token);
            if (found == null) return null;
            var details = await gateway.ConfirmAsync(found, reference, customerReference, customerId, plan.Handle, token);
            await claims.CompleteAsync(reference, details.Id, token);
            return details;
        }

        var existing = await FindAsync(ct);
        if (existing != null) return new(existing, false);
        var claim = NewClaim(reference, customerReference, plan.Handle);
        if (!await claims.TryClaimAsync(claim, ct)) return new(await FindAsync(ct), false);
        try
        {
            var created = await gateway.CreateSubscriptionAsync(reference, customerId, plan.Handle, collection, ct);
            var details = await gateway.ConfirmAsync(created, reference, customerReference, customerId, plan.Handle, ct);
            await claims.CompleteAsync(reference, details.Id, ct);
            if (details.PriceInCents != plan.PriceInCents || details.Currency != plan.Currency)
                logger.LogWarning("Maxio confirmed a subscription at a different price than the offered snapshot.");
            return new(details, true);
        }
        catch (Exception ex) when (IsUncertainWrite(ex))
        {
            return new(await RecoverAsync(claim, ex, FindAsync), false);
        }
    }

    private async Task<Customer?> EnsureCustomerAsync(string reference, string? email, CancellationToken ct)
    {
        async Task<Customer?> FindAsync(CancellationToken token)
        {
            var found = await gateway.FindCustomerAsync(reference, token);
            if (found != null) await claims.CompleteAsync(reference, found.Id!.Value, token);
            return found;
        }

        var existing = await FindAsync(ct);
        if (existing != null) return existing;
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email)
            throw new BillingException(422, "billing_email_required", "A valid email on your account is required to subscribe.");
        var claim = NewClaim(reference, reference, null);
        if (!await claims.TryClaimAsync(claim, ct)) return await FindAsync(ct);
        try
        {
            var created = await gateway.CreateCustomerAsync(reference, address.Address, ct);
            await claims.CompleteAsync(reference, created.Id!.Value, ct);
            return created;
        }
        catch (Exception ex) when (IsUncertainWrite(ex))
        {
            return await RecoverAsync(claim, ex, FindAsync);
        }
    }

    private BillingClaim NewClaim(string reference, string customer, string? handle) => new()
    {
        Reference = reference, Scope = _scope, CustomerReference = customer, PlanHandle = handle,
        NextCheckAt = DateTimeOffset.UtcNow.AddSeconds(30)
    };

    private async Task<T?> RecoverAsync<T>(BillingClaim claim, Exception exception,
        Func<CancellationToken, Task<T?>> lookup) where T : class
    {
        int? status = exception is ApiException api ? (int)api.StatusCode : null;
        logger.LogWarning("Maxio {WriteKind} write did not confirm ({FailureKind}, {ProviderStatus}); reconciling.",
            claim.PlanHandle == null ? "customer" : "subscription", exception.GetType().Name, status);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        T? observed;
        try { observed = await lookup(deadline.Token); }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            return null; // The persisted fence lets the worker reconcile without a second write.
        }
        if (observed != null) return observed;

        // Only explicit refusals or an auth failure are safe to release. A malformed success,
        // transport failure, conflict, or uncertain provider response keeps the dispatch fence.
        if (exception is AuthSchemeException || status is 400 or 401 or 403 or 404 ||
            exception is ApiException<CreateSubscriptionError> { Error: var subscriptionError }
                && subscriptionError.TryGetErrorListResponseModel(out var rejection) && rejection.Errors.Count > 0)
        {
            await claims.ReleaseAsync(claim, deadline.Token);
            throw status is 400 or 422
                ? new BillingException(422, "billing_signup_rejected", "Billing could not accept this subscription.")
                : new BillingException(502, "billing_upstream_error", "Billing could not process the subscription.");
        }
        return null;
    }

    private static bool IsUncertainWrite(Exception ex) => ex is SdkException or BillingException or OperationCanceledException;

    public async Task<SubscriptionAccount> GetAccountAsync(string userId, bool sandboxOnly, CancellationToken ct)
    {
        await gateway.ReadSiteAsync(sandboxOnly, ct);
        var reference = CustomerReference(userId);
        var customer = await gateway.FindCustomerAsync(reference, ct);
        var pending = await claims.PendingPlansAsync(_scope, reference, ct);
        var subscriptions = new List<SubscriptionDetails>();
        if (customer != null)
        {
            foreach (var row in await gateway.ListSubscriptionsAsync(customer.Id!.Value, ct))
            {
                var subscription = row?.Subscription ??
                    throw new BillingException(502, "billing_invalid_response", "Billing returned an incomplete subscription.");
                MaxioGateway.VerifySubscription(subscription, reference, customer.Id.Value);
                var handle = subscription.Product?.Handle;
                if (handle == null || (subscription.Product?.ProductFamily?.Handle != settings.ProductFamilyHandle &&
                    subscription.Reference != SubscriptionReference(reference, handle))) continue;
                subscriptions.Add(MaxioGateway.MapSubscription(subscription));
            }
        }
        return new(subscriptions, pending.Except(subscriptions.Select(x => x.PlanHandle)).ToArray());
    }

    public async Task ReconcileAsync(bool sandboxOnly, CancellationToken ct)
    {
        var batch = await claims.DueAsync(_scope, DateTimeOffset.UtcNow, ct);
        if (batch.Length == 0) return;
        var site = await gateway.ReadSiteAsync(sandboxOnly, ct);
        SubscriptionPlans? catalog = null;
        foreach (var claim in batch)
        {
            try
            {
                await claims.DeferAsync(claim, ct);
                var customer = await gateway.FindCustomerAsync(claim.CustomerReference, ct);
                if (customer == null) continue;
                if (claim.PlanHandle == null)
                    await claims.CompleteAsync(claim.Reference, customer.Id!.Value, ct);
                else if (claim.Reference.StartsWith(IntentPrefix, StringComparison.Ordinal))
                {
                    catalog ??= await gateway.GetOfferedPlansAsync(site, ct);
                    if (catalog.IsTruncated) continue;
                    var plan = catalog.Plans.SingleOrDefault(x => x.Handle == claim.PlanHandle);
                    if (plan == null) continue;
                    var signup = await EnrollAsync(claim.CustomerReference, customer, plan, CollectionFor(site), ct);
                    if (signup.Subscription != null)
                        await claims.CompleteAsync(claim.Reference, signup.Subscription.Id, ct);
                }
                else if (await gateway.FindSubscriptionAsync(claim.Reference, ct) is { } subscription)
                {
                    var confirmed = await gateway.ConfirmAsync(subscription, claim.Reference,
                        claim.CustomerReference, customer.Id!.Value, claim.PlanHandle, ct);
                    await claims.CompleteAsync(claim.Reference, confirmed.Id, ct);
                }
            }
            catch (BillingException ex)
            {
                if (ex.Status == 422 && claim.Reference.StartsWith(IntentPrefix, StringComparison.Ordinal))
                    await claims.RemovePendingAsync(claim.Reference, ct);
                logger.LogWarning("Maxio reconciliation is still pending ({BillingCode}).", ex.Code);
            }
        }
    }
}
