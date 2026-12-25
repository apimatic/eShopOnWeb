using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class BillingWrites(BillingClaimStore store, ILogger<BillingWrites> logger)
{
    // Null means pending, not permission to resend. Only the PK winner can call create.
    public async Task<(T? Result, bool Created)> EnsureAsync<T>(BillingClaim claim,
        Func<CancellationToken, Task<T?>> lookup, Func<CancellationToken, Task<T>> create,
        Func<T, int> id, CancellationToken work, CancellationToken deadline) where T : class
    {
        var existing = await lookup(work);
        if (existing != null) return (existing, false);

        if (!await store.TryClaimAsync(claim, work))
        {
            logger.LogWarning("Concurrent or unresolved billing request");
            for (int i = 0; i < 20; i++)
            {
                var owner = await store.GetAsync(claim, work);
                if (owner == null) throw new BillingException(BillingError.Unavailable);
                if (owner.ProviderId != null)
                {
                    var replay = await lookup(work);
                    if (replay == null || id(replay) != owner.ProviderId) throw new BillingException(BillingError.Conflict);
                    return (replay, false);
                }
                if (i == 19 && owner.ProductHandle != claim.ProductHandle)
                    throw new BillingException(BillingError.Conflict);
                await Task.Delay(100, work);
            }
            return (null, false);
        }

        try
        {
            existing = await lookup(work);
            work.ThrowIfCancellationRequested();
        }
        catch
        {
            // No create was dispatched.
            await store.ReleaseAsync(claim, deadline);
            throw;
        }

        T? value = existing;
        if (value == null)
        {
            try
            {
                value = await create(work);
            }
            catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
            {
                var status = ex is ApiException api ? (int)api.StatusCode : 0;
                logger.LogWarning("Reconciling billing write: {Kind}, status {Status}", ex.GetType().Name, status);
                try
                {
                    value = await lookup(deadline);
                }
                catch (Exception read) when (read is SdkException or BillingException or OperationCanceledException)
                {
                    // The committed claim remains visible to the recovery worker.
                    return (null, false);
                }
                if (value == null)
                {
                    if (IsRefusal(ex, status))
                    {
                        await store.ReleaseAsync(claim, deadline);
                        if (status is 400 or 422) throw new BillingException(BillingError.Rejected);
                        throw;
                    }
                    return (null, false);
                }
            }
        }
        await store.RecordAsync(claim, id(value), deadline);
        return (value, existing == null);
    }

    private static bool IsRefusal(Exception ex, int status) => ex switch
    {
        AuthSchemeException => true,
        ApiException<CreateCustomerError> customer when customer.Error.TryGetCustomerErrorResponseModel(out var body)
            => body.Errors != null && !body.Errors.TryGetUnknown(out _),
        ApiException<CreateSubscriptionError> subscription when subscription.Error.TryGetErrorListResponseModel(out var body)
            => body.Errors.Count > 0 && !body.AdditionalProperties.TryGetElement("action_link", out _),
        _ => status is >= 400 and < 500 and not (408 or 422)
    };
}
