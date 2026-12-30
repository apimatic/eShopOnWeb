using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly EnrollmentLock _enrollmentLock;

    public MaxioBilling(HttpClient http, IOptions<MaxioOptions> options, EnrollmentLock enrollmentLock)
    {
        _client = new MaxioClient(http, options.Value);
        _enrollmentLock = enrollmentLock;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.GetProductsAsync(cancellationToken);
        var site = await _client.GetSiteAsync(cancellationToken);
        return products.Select(p => p.ToPlan(site.Currency, p.PriceInCents)).ToList();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _client.GetSubscriptionsAsync(customer, cancellationToken);
        return subscriptions.Select(s => s.ToDetails()).ToList();
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var products = await _client.GetProductsAsync(cancellationToken);
        if (!products.Any(p => p.Handle == productHandle))
        {
            throw new BillingException(BillingError.PlanUnavailable);
        }

        var reference = CustomerReference(userId);
        return await _enrollmentLock.RunAsync(reference, async () =>
        {
            var customer = await EnsureCustomerAsync(reference, email, cancellationToken);
            var subscriptions = await _client.GetSubscriptionsAsync(customer, cancellationToken);
            var existing = subscriptions.FirstOrDefault(s => s.Product?.Handle == productHandle);
            if (existing is not null)
            {
                return new Enrollment(existing.ToDetails(), false);
            }

            // Deterministic across retries, even if the first response is lost.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}:{productHandle}"));
            var subscriptionReference = $"eshop-{Convert.ToHexString(key)}";
            try
            {
                var created = await _client.CreateSubscriptionAsync(customer, productHandle, subscriptionReference, cancellationToken);
                return new Enrollment(created.ToDetails(), true);
            }
            catch (BillingException ex) when (ex.Error == BillingError.Rejected)
            {
                // Another writer may have enrolled this customer. Never replay a POST blindly.
                var current = await _client.GetSubscriptionsAsync(customer, cancellationToken);
                var match = current.FirstOrDefault(s => s.Reference == subscriptionReference && s.Product?.Handle == productHandle);
                if (match is null)
                {
                    throw;
                }
                return new Enrollment(match.ToDetails(), false);
            }
        }, cancellationToken);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await _client.FindCustomerAsync(reference, ct);
        if (existing is not null)
        {
            return existing;
        }
        try
        {
            return await _client.CreateCustomerAsync(reference, email, ct);
        }
        catch (BillingException ex) when (ex.Error == BillingError.Rejected)
        {
            var customer = await _client.FindCustomerAsync(reference, ct);
            if (customer is null)
            {
                throw;
            }
            return customer;
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";
}
