using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class SubscriptionService(PlanCatalog plans, MaxioAccounts accounts, BillingClaimStore claims,
    MaxioSettings settings, ILogger<SubscriptionService> logger) : ISubscriptionService
{
    private string CustomerReference(string userId) => MaxioSettings.Reference("customer", settings.Site, userId);

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct) =>
        ExecuteAsync(() => plans.ListAsync(ct));

    public Task<SubscriptionAccount> GetAccountAsync(string userId, CancellationToken ct) => ExecuteAsync(async () =>
    {
        var reference = CustomerReference(userId);
        var customer = await accounts.FindCustomerAsync(reference, ct);
        var pending = await claims.HasPendingAsync(reference, ct);
        return new SubscriptionAccount(customer == null ? [] :
            await accounts.ListAsync(customer.Id!.Value, reference, settings.ProductFamilyHandle, ct), pending);
    });

    public Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct) => ExecuteAsync(async () =>
    {
        var started = Stopwatch.GetTimestamp();
        var (plan, collection) = await plans.RequireOfferedPlanAsync(productHandle, ct);
        var reference = CustomerReference(userId);
        var customerClaim = new BillingClaim { Site = settings.Site, Reference = reference, CustomerReference = reference };
        var (customer, _) = await CreateOnceAsync(customerClaim,
            () => accounts.FindCustomerAsync(reference, ct),
            () => accounts.CreateCustomerAsync(reference, email, ct), c => c.Id!.Value, started, ct);

        var claim = new BillingClaim
        {
            Site = settings.Site, Family = settings.ProductFamilyHandle, ProductHandle = plan.Handle,
            Reference = MaxioSettings.Reference("subscription", reference, settings.ProductFamilyHandle, plan.Handle),
            CustomerReference = reference, CustomerId = customer.Id
        };
        var (subscription, created) = await CreateOnceAsync(claim,
            () => accounts.FindEnrollmentAsync(claim, ct),
            () => accounts.CreateSubscriptionAsync(claim, collection, ct), s => s.Id, started, ct);
        return new Enrollment(subscription, created);
    });

    private async Task<(T Result, bool Created)> CreateOnceAsync<T>(BillingClaim claim,
        Func<Task<T?>> find, Func<Task<T>> create, Func<T, int> id, long started, CancellationToken ct) where T : class
    {
        var existing = await find();
        if (existing != null) return (existing, false);
        if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(15)) throw new BillingException(BillingError.Timeout);
        if (!await claims.TryClaimAsync(claim, ct))
            throw new BillingException(BillingError.Pending);

        T result;
        try
        {
            result = await create();
        }
        catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
        {
            var status = ex is ApiException api ? (int)api.StatusCode : 0;
            // Never release an ambiguous claim. Even a successful response may have
            // become unreadable after the provider committed the write.
            var refused = status is >= 400 and < 500 and not 408 || ex is AuthSchemeException;
            logger.LogWarning("Billing write returned {Status}; checking outcome", status);
            if (!ct.IsCancellationRequested && (!refused || status is 409 or 422))
            {
                var recovered = await TryRecoverAsync(find);
                if (recovered != null)
                {
                    await ConfirmAsync(claim, id(recovered), ct);
                    return (recovered, false);
                }
            }
            if (!refused) throw new BillingException(BillingError.Pending);
            await claims.ReleaseAsync(claim, ct);
            throw;
        }
        await ConfirmAsync(claim, id(result), ct);
        return (result, true);
    }

    private async Task<T?> TryRecoverAsync<T>(Func<Task<T?>> find) where T : class
    {
        try { return await find(); }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            logger.LogWarning("Billing outcome check unavailable; retaining pending claim");
            throw new BillingException(BillingError.Pending);
        }
    }

    private async Task ConfirmAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        try { await claims.RecordAsync(claim, id, ct); }
        catch (Exception)
        {
            // The verified provider result is authoritative. Recovery will finish
            // bookkeeping from the durable claim if the local store is unavailable.
            logger.LogError("Billing confirmation not saved; scheduled for reconciliation");
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<Task<T>> operation)
    {
        try { return await operation(); }
        catch (SdkException ex)
        {
            var status = ex is ApiException api ? (int)api.StatusCode : 0;
            var error = ex switch
            {
                SdkTimeoutException => BillingError.Timeout,
                SdkConnectionException => BillingError.Unavailable,
                ApiException<CreateCustomerError> c when c.Error.TryGetCustomerErrorResponseModel(out _) => BillingError.Rejected,
                ApiException<CreateSubscriptionError> s when s.Error.TryGetErrorListResponseModel(out _) => BillingError.Rejected,
                _ when status is 400 or 422 => BillingError.Rejected,
                _ when status == 409 => BillingError.Conflict,
                _ when status is 408 or 429 or >= 500 => BillingError.Unavailable,
                _ => BillingError.InvalidResponse
            };
            logger.Log(error == BillingError.InvalidResponse ? LogLevel.Error : LogLevel.Warning,
                "Billing provider {Failure} ({Status})", ex.GetType().Name, status);
            throw new BillingException(error);
        }
    }
}
