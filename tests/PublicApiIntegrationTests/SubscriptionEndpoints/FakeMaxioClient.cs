using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>In-memory Maxio stand-in used to exercise the subscription endpoints offline.</summary>
internal sealed class FakeMaxioClient : IMaxioClient
{
    private readonly Dictionary<string, MaxioCustomer> _customers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MaxioSubscription> _subscriptions = new(StringComparer.Ordinal);

    public int CreatedCustomers { get; private set; }
    public int CreatedSubscriptions { get; private set; }
    public bool ThrowApiError { get; set; }

    public Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(new[]
        {
            new MaxioProduct
            {
                Id = 1, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900,
                Interval = 1, IntervalUnit = "month"
            },
            new MaxioProduct
            {
                Id = 2, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900,
                Interval = 1, IntervalUnit = "month"
            }
        });
    }

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        _customers.TryGetValue(reference, out var customer);
        return Task.FromResult(customer);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken)
    {
        CreatedCustomers++;
        var customer = new MaxioCustomer
        {
            Id = 100 + _customers.Count,
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Reference = reference,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _customers[reference] = customer;
        return Task.FromResult(customer);
    }

    public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        _subscriptions.TryGetValue(reference, out var subscription);
        return Task.FromResult(subscription);
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string reference, CancellationToken cancellationToken)
    {
        if (ThrowApiError)
        {
            throw new MaxioApiException(System.Net.HttpStatusCode.UnprocessableEntity,
                System.Net.Http.HttpMethod.Post, "subscriptions.json", new[] { "No payment method was on file." }, "{}");
        }

        CreatedSubscriptions++;
        var plan = ListProductsForFamilyAsync("eshop-subscribe", cancellationToken).Result
            .First(product => product.Handle == productHandle);
        var subscription = new MaxioSubscription
        {
            Id = 200 + _subscriptions.Count,
            Reference = reference,
            State = "active",
            ProductPriceInCents = plan.PriceInCents,
            Product = plan,
            Customer = _customers.Values.First(customer => customer.Id == customerId),
            CreatedAt = DateTimeOffset.UtcNow,
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1)
        };
        _subscriptions[reference] = subscription;
        return Task.FromResult(subscription);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
            _subscriptions.Values.Where(subscription => subscription.Customer?.Id == customerId).ToList());
    }
}
