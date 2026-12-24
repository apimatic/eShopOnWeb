using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IBillingReconciler
{
    Task RecoverPendingAsync(CancellationToken ct);
}

internal sealed class SubscriptionService(MaxioGateway gateway, BillingClaimStore claims,
    IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger) : ISubscriptionService, IBillingReconciler
{
    private static string Digest(params string[] parts)
    {
        var text = string.Concat(parts.Select(p => $"{p.Length}:{p}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string CustomerReference(Shopper shopper) => "ec1-" + Digest("eshop", shopper.Id);
    internal string Scope { get; } = Digest(string.IsNullOrEmpty(settings.Value.BaseUrl)
        ? settings.Value.Subdomain.ToLowerInvariant() : settings.Value.BaseUrl) + ":";

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) => BoundedAsync(gateway.ListPlansAsync, ct);

    public Task<IReadOnlyList<SubscriptionSummary>> ListAsync(Shopper shopper, CancellationToken ct) =>
        BoundedAsync<IReadOnlyList<SubscriptionSummary>>(async token =>
        {
            var reference = CustomerReference(shopper);
            var customer = await gateway.FindCustomerAsync(reference, token);
            if (customer == null) return [];
            var subscriptions = await gateway.ListAsync(customer.Id!.Value, reference, token);
            return subscriptions.Select(MaxioGateway.Summary).ToList();
        }, ct);

    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await gateway.ListPlansAsync(ct);
        if (catalog.IsTruncated) throw new BillingException(503, "The plan catalog is incomplete.");
        return catalog.Plans.SingleOrDefault(p => p.Handle == handle)
            ?? throw new BillingException(422, "Select a currently offered subscription plan.");
    }

    public Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken ct) =>
        BoundedAsync<Enrollment>(async token =>
        {
            var start = Stopwatch.GetTimestamp();
            var plan = await RequireOfferedPlanAsync(productHandle, token);
            var reference = CustomerReference(shopper);
            var customer = await gateway.FindCustomerAsync(reference, token);
            if (customer == null)
            {
                if (string.IsNullOrWhiteSpace(shopper.Email) || !new EmailAddressAttribute().IsValid(shopper.Email))
                    throw new BillingException(422, "Add a valid email to your account before subscribing.");
                var claim = new BillingClaim { Key = Scope + Digest(reference), CustomerReference = reference, Reference = reference };
                (customer, _) = await EnsureAsync(claim, () => gateway.FindCustomerAsync(reference, token),
                    () => gateway.CreateCustomerAsync(shopper.Email, reference, token), c => c.Id!.Value, start, token);
                if (customer == null) return new(null, false);
            }

            var enrollment = "es1-" + Digest(reference, settings.Value.ProductFamilyHandle, plan.Handle);
            var intent = new BillingClaim
            {
                Key = Scope + Digest(enrollment), CustomerReference = reference, CustomerId = customer.Id,
                Reference = enrollment, ProductHandle = plan.Handle
            };
            var existing = await gateway.FindEnrollmentAsync(intent, token);
            if (existing != null) return new(MaxioGateway.Summary(existing), false);
            var (subscription, created) = await EnsureAsync(intent, () => gateway.FindEnrollmentAsync(intent, token),
                () => gateway.CreateEnrollmentAsync(intent, token), s => s.Id!.Value, start, token);
            return new(subscription == null ? null : MaxioGateway.Summary(subscription), created);
        }, ct);

    // Only the committed insert winner may dispatch a POST. Re-read after winning:
    // a previous owner might have finished between the first lookup and our insert.
    private async Task<(T? Result, bool Created)> EnsureAsync<T>(BillingClaim claim, Func<Task<T?>> read,
        Func<Task<T>> create, Func<T, int> id, long start, CancellationToken ct) where T : class
    {
        if (!await claims.TryClaimAsync(claim, ct)) return (await read(), false);
        T? result;
        try
        {
            result = await read();
            if (result == null && Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(15))
                throw new BillingException(504, "Billing took too long to respond.");
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            // Nothing was sent. Do not strand a claim if the shopper has disconnected.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await claims.ReleaseAsync(claim, cleanup.Token);
            throw;
        }

        bool created = false;
        if (result == null)
        {
            try
            {
                result = await create();
                created = true;
            }
            catch (BillingException ex) when (ex.StatusCode == 422)
            {
                await claims.ReleaseAsync(claim, ct);
                throw;
            }
            catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 and not 408)
            {
                // A rejected create can be a reference conflict. Only an exact recovery
                // counts, never provider message text or a match on price alone.
                try
                {
                    if ((int)ex.StatusCode is 409 or 422) result = await read();
                }
                finally
                {
                    if (result == null) await claims.ReleaseAsync(claim, ct);
                }
                if (result == null) throw;
            }
            catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
            {
                logger.LogWarning("Billing write unconfirmed; reconciling by reference");
                if (ct.IsCancellationRequested) return (null, false);
                try { result = await read(); }
                catch (Exception failure) when (failure is SdkException or BillingException or OperationCanceledException)
                {
                    return (null, false); // worker owns the pending intent
                }
                // A legacy enrollment blocks a new write, but does not prove the
                // outcome of an ambiguous POST sent with a different reference.
                if (result == null || result is Subscription recovered && recovered.Reference != claim.Reference)
                    return (null, false);
            }
        }
        if (result is Subscription subscription && subscription.Reference != claim.Reference)
        {
            await claims.ReleaseAsync(claim, ct);
            return (result, false);
        }
        try { await claims.CompleteAsync(claim, id(result), ct); }
        catch (Exception ex) when (ex is Microsoft.EntityFrameworkCore.DbUpdateException or OperationCanceledException)
        {
            // A confirmed provider result remains valid. The worker will repair the receipt.
            logger.LogWarning("Billing receipt not recorded; reconciliation required");
        }
        return (result, created);
    }

    public async Task RecoverPendingAsync(CancellationToken ct)
    {
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scan.CancelAfter(TimeSpan.FromSeconds(20));
        foreach (var claim in await claims.DueAsync(Scope, scan.Token))
        {
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try { await ReconcileAsync(claim, deadline.Token); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError("Could not reconcile intent {Owner} ({Kind})", claim.Owner, ex.GetType().Name);
            }
        }
    }

    private async Task ReconcileAsync(BillingClaim claim, CancellationToken ct)
    {
        int? id = null;
        try
        {
            if (claim.CustomerId == null)
                id = (await gateway.FindCustomerAsync(claim.CustomerReference, ct))?.Id;
            else
            {
                var subscription = await gateway.FindEnrollmentAsync(claim, ct);
                if (subscription?.Reference == claim.Reference) id = subscription.Id;
            }
        }
        catch (Exception ex) when (ex is SdkException or BillingException)
        {
            logger.LogWarning("Cannot verify billing write yet");
        }
        if (id.HasValue) await claims.CompleteAsync(claim, id.Value, ct);
        else
        {
            await claims.DeferAsync(claim, ct);
            if (claim.Checks >= 5) logger.LogError("Billing intent {Owner} still unresolved after {Checks} checks", claim.Owner, claim.Checks);
        }
    }

    private static async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try { return await action(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing took too long to respond.");
        }
        catch (SdkException ex)
        {
            throw ex switch
            {
                SdkTimeoutException => new BillingException(504, "Billing took too long to respond."),
                SdkConnectionException => new BillingException(503, "Billing is temporarily unavailable."),
                ApiException api => (int)api.StatusCode switch
                {
                    400 or 409 or 422 => new BillingException((int)api.StatusCode, "Billing could not accept this request."),
                    429 or 503 => new BillingException(503, "Billing is temporarily unavailable."),
                    _ => BillingException.InvalidResponse()
                },
                _ => new BillingException(502, "Billing is unavailable.")
            };
        }
    }
}
