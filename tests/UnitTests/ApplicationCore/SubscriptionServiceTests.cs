using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore;

public class SubscriptionServiceTests
{
    [Fact]
    public async Task SubscribeAsync_IsIdempotentForTheSameUserAndPlan()
    {
        var maxio = new FakeMaxioClient();
        var service = new SubscriptionService(maxio, Substitute.For<IAppLogger<SubscriptionService>>());

        var first = await service.SubscribeAsync("user-1", "user@example.com", "eshop-pro");
        var second = await service.SubscribeAsync("user-1", "user@example.com", "eshop-pro");

        Assert.True(first.CreatedNow);
        Assert.False(second.CreatedNow);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, maxio.CustomersCreated);
        Assert.Equal(1, maxio.SubscriptionsCreated);
    }

    [Fact]
    public async Task SubscribeAsync_ForADifferentUser_CreatesASeparateCustomer()
    {
        var maxio = new FakeMaxioClient();
        var service = new SubscriptionService(maxio, Substitute.For<IAppLogger<SubscriptionService>>());

        await service.SubscribeAsync("user-1", "one@example.com", "eshop-pro");
        await service.SubscribeAsync("user-2", "two@example.com", "eshop-pro");

        Assert.Equal(2, maxio.CustomersCreated);
        Assert.Equal(2, maxio.SubscriptionsCreated);
        Assert.Single(await service.GetSubscriptionsAsync("user-1"));
        Assert.Single(await service.GetSubscriptionsAsync("user-2"));
    }

    [Fact]
    public async Task GetSubscriptionsAsync_WhenUserHasNoCustomer_ReturnsEmpty()
    {
        var maxio = new FakeMaxioClient();
        var service = new SubscriptionService(maxio, Substitute.For<IAppLogger<SubscriptionService>>());

        Assert.Empty(await service.GetSubscriptionsAsync("unknown-user"));
    }

    [Fact]
    public async Task SubscribeAsync_RejectsAPlanOutsideTheConfiguredFamily()
    {
        var maxio = new FakeMaxioClient();
        var service = new SubscriptionService(maxio, Substitute.For<IAppLogger<SubscriptionService>>());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SubscribeAsync("user-1", "user@example.com", "not-a-plan"));
        Assert.Equal(0, maxio.SubscriptionsCreated);
    }

    [Fact]
    public async Task SubscribeAsync_RecoversFromAPostResponseThatWasLost()
    {
        var maxio = new FakeMaxioClient { ThrowOnceAfterCreate = true };
        var service = new SubscriptionService(maxio, Substitute.For<IAppLogger<SubscriptionService>>());

        var result = await service.SubscribeAsync("user-1", "user@example.com", "eshop-pro");

        Assert.False(result.CreatedNow);
        Assert.Equal(1, maxio.SubscriptionsCreated);
    }

    private sealed class FakeMaxioClient : IMaxioBillingClient
    {
        private static readonly MaxioPlan Plan = new()
        {
            Handle = "eshop-pro",
            Name = "Pro Plan",
            Description = "Pro",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
        };

        private readonly Dictionary<string, MaxioCustomer> _customers = new();
        private readonly Dictionary<long, List<MaxioSubscription>> _subscriptions = new();

        public int CustomersCreated { get; private set; }
        public int SubscriptionsCreated { get; private set; }
        public bool ThrowOnceAfterCreate { get; set; }

        public Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioPlan>>(new[] { Plan });

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customers.TryGetValue(reference, out var customer) ? customer : null);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomer customer, CancellationToken cancellationToken = default)
        {
            CustomersCreated++;
            if (_customers.ContainsKey(customer.Reference))
            {
                throw new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." });
            }

            var stored = new MaxioCustomer
            {
                Id = 100 + CustomersCreated,
                Reference = customer.Reference,
                Email = customer.Email,
            };
            _customers[customer.Reference] = stored;
            return Task.FromResult(stored);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            var list = _subscriptions.TryGetValue(customerId, out var subscriptions)
                ? subscriptions
                : new List<MaxioSubscription>();
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(list.ToList().AsReadOnly());
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionCommand command, CancellationToken cancellationToken = default)
        {
            SubscriptionsCreated++;
            var subscription = new MaxioSubscription
            {
                Id = 1000 + SubscriptionsCreated,
                State = "active",
                Reference = command.SubscriptionReference,
                CustomerId = command.CustomerId,
                PlanHandle = command.ProductHandle,
                PlanName = Plan.Name,
                PriceInCents = Plan.PriceInCents,
                NextBillingAt = DateTimeOffset.Parse("2027-01-01T00:00:00+00:00"),
            };

            if (!_subscriptions.TryGetValue(command.CustomerId, out var list))
            {
                list = new List<MaxioSubscription>();
                _subscriptions[command.CustomerId] = list;
            }
            list.Add(subscription);

            if (ThrowOnceAfterCreate)
            {
                ThrowOnceAfterCreate = false;
                // Maxio answers a retried uniqueness_token with 409 after the
                // first attempt actually succeeded but its response was lost.
                throw new MaxioApiException(409, new[] { "DuplicatePrevention::DuplicateSubmissionError" });
            }

            return Task.FromResult(subscription);
        }
    }
}
