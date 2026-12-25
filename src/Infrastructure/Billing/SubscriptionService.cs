using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class SubscriptionService(PlanCatalog catalog, MaxioAccounts accounts, BillingClaimStore store,
    BillingWrites writes, ILogger<SubscriptionService> logger) : ISubscriptionService
{
    private record CustomerLink(int Id);

    public Task<PlanList> PlansAsync(CancellationToken ct) => RunAsync("plans", async (site, work, _) =>
    {
        var result = await catalog.ListOfferedAsync(site, work);
        if (result.IsPartial) logger.LogWarning("Product scan reached limit");
        return result;
    }, ct);

    public Task<SubscriptionList> AccountAsync(string userId, CancellationToken ct) => RunAsync("account", async (site, work, _) =>
    {
        var reference = Reference("cust", userId);
        var customer = await accounts.CustomerAsync(reference, work);
        var rows = customer == null ? [] : (await accounts.ListAsync(customer.Value, reference, work))
            .Select(MaxioAccounts.Summary).ToArray();
        return new SubscriptionList(rows, await store.PendingAsync(site.Id, reference, work));
    }, ct);

    public Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken ct) =>
        RunAsync("subscribe", async (site, work, deadline) =>
        {
            await catalog.RequireOfferedAsync(site, productHandle, work);
            var reference = Reference("cust", shopper.Id);
            var claim = new BillingClaim
            {
                SiteId = site.Id, Reference = reference, CustomerReference = reference,
                FamilyHandle = site.Family, ProductHandle = productHandle
            };
            var (customer, _) = await writes.EnsureAsync<CustomerLink>(claim,
                async token => await accounts.CustomerAsync(reference, token) is int id ? new(id) : null,
                async token => new(await accounts.CreateCustomerAsync(reference, shopper.Email, token)),
                c => c.Id, work, deadline);
            if (customer == null) return new Enrollment(null, false);
            return await EnrollAsync(site, claim, customer.Id, work, deadline);
        }, ct, write: true);

    internal async Task<Enrollment> EnrollAsync(BillingSite site, BillingClaim customer, int id, CancellationToken work, CancellationToken deadline)
    {
        var claim = new BillingClaim
        {
            SiteId = customer.SiteId, CustomerReference = customer.Reference, CustomerId = id,
            FamilyHandle = customer.FamilyHandle, ProductHandle = customer.ProductHandle,
            Reference = Reference("plan", customer.Reference, customer.FamilyHandle, customer.ProductHandle)
        };
        var (result, created) = await writes.EnsureAsync<SubscriptionSummary>(claim,
            token => accounts.FindAsync(claim, token), token => accounts.CreateSubscriptionAsync(claim, site.Collection, token),
            s => s.SubscriptionId, work, deadline);
        logger.LogInformation("Subscription resolved: {Outcome}", result == null ? "pending" : created ? "created" : "existing");
        return new(result, created);
    }

    private static string Reference(string kind, params string[] parts)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(kind);
        foreach (var part in parts) writer.Write(part); // length-prefixed, stable, no email on the wire
        return $"eshop-{kind}-v1-{Convert.ToHexString(SHA256.HashData(bytes.ToArray()))}";
    }

    private async Task<T> RunAsync<T>(string operation, Func<BillingSite, CancellationToken, CancellationToken, Task<T>> run,
        CancellationToken ct, bool write = false)
    {
        var start = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(write ? 30 : 15));
        using var work = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        if (write) work.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var site = await catalog.SiteAsync(work.Token);
            return await run(site, work.Token, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingError.Timeout);
        }
        catch (SdkException ex)
        {
            var status = ex is ApiException api ? (int)api.StatusCode : 0;
            logger.LogError("Billing {Operation} failed: {Failure} {Status}", operation, ex.GetType().Name, status);
            throw new BillingException(ex switch
            {
                SdkTimeoutException => BillingError.Timeout,
                SdkConnectionException => BillingError.Unavailable,
                _ when status is 429 or >= 500 => BillingError.Unavailable,
                _ when status == 409 => BillingError.Conflict,
                _ => BillingError.InvalidResponse
            });
        }
        finally
        {
            logger.LogInformation("Billing {Operation} trace {TraceId} took {Ms}ms", operation, Activity.Current?.TraceId,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }
}
