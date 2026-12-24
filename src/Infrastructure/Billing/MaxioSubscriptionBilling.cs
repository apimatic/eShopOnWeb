using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBilling : ISubscriptionBilling
{
    // Coalesce double-clicks in process. The database primary key arbitrates between hosts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly AppIdentityDbContext _identity;
    private readonly MaxioClient _client;
    private readonly ILogger<MaxioSubscriptionBilling> _logger;

    public MaxioSubscriptionBilling(HttpClient http, IOptions<MaxioOptions> options, AppIdentityDbContext identity,
        ILogger<MaxioSubscriptionBilling> logger)
    {
        _identity = identity;
        _logger = logger;
        _client = new MaxioClient(http, options.Value.ProductFamilyHandle, logger);
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken) =>
        _client.GetPlansAsync(cancellationToken);

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await _client.GetSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<EnrollmentResult> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await GetPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle))
                throw new BillingException(BillingFailure.PlanNotFound);

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var subscriptions = await _client.GetSubscriptionsAsync(customer, cancellationToken);
            var existing = subscriptions.FirstOrDefault(s => s.Plan.Handle == productHandle);
            if (existing != null) return new(existing, false);

            return await EnrollAsync(customer, productHandle, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MaxioClient.Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await _client.FindCustomerAsync(reference, ct);
        if (existing != null) return existing;
        try
        {
            return await _client.CreateCustomerAsync(reference, email, ct);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            // A concurrent request may have won Maxio's unique customer reference.
            return await _client.FindCustomerAsync(reference, ct) ?? throw new BillingException(BillingFailure.Rejected);
        }
    }

    private async Task<EnrollmentResult> EnrollAsync(MaxioClient.Customer customer, string handle, CancellationToken ct)
    {
        var key = $"{customer.Reference}:{customer.Id}:{handle}";
        var reservation = new SubscriptionEnrollment { Reference = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) };
        var reservations = _identity.SubscriptionEnrollments;
        if (await reservations.AnyAsync(x => x.Reference == reservation.Reference, ct))
            throw new BillingException(BillingFailure.EnrollmentUnconfirmed);

        reservations.Add(reservation);
        try
        {
            await _identity.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            if (await reservations.AnyAsync(x => x.Reference == reservation.Reference, ct))
                throw new BillingException(BillingFailure.EnrollmentUnconfirmed);
            throw;
        }

        // Once reserved, finish dispatch even if the caller disconnects. A timeout may
        // mean Maxio committed: retain the guard and reconcile by reading on retry.
        try
        {
            var created = await _client.CreateSubscriptionAsync(customer, handle, reservation.Reference, CancellationToken.None);
            return new(created, true);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Rejected or BillingFailure.NotProcessed)
        {
            reservations.Remove(reservation);
            await _identity.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Unconfirmed Maxio enrollment {Reference}: {Failure}. Reservation retained for reconciliation.",
                reservation.Reference, ex.Failure);
            throw;
        }
    }
}
