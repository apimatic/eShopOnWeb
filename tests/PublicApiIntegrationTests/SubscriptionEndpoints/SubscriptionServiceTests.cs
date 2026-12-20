using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private const string Reference = "user@example.com";

    [TestMethod]
    public async Task RepeatSubscribeReturnsExistingSubscriptionInsteadOfCreatingAnother()
    {
        var maxio = new FakeMaxioClient();
        var service = CreateService(maxio);

        var first = await service.SubscribeAsync(Reference, "pro", CancellationToken.None);
        var second = await service.SubscribeAsync(Reference, "pro", CancellationToken.None);

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual(299m, first.Subscription.Price);
        Assert.AreEqual("2027-01-01T00:00:00Z", first.Subscription.NextBillingDate);
        Assert.AreEqual(1, maxio.CreateCustomerCalls);
        Assert.AreEqual(1, maxio.CreateSubscriptionCalls);
        Assert.AreEqual($"{Reference}:pro", maxio.LastCreate?.Reference);
        Assert.AreEqual("remittance", maxio.LastCreate?.PaymentCollectionMethod);
    }

    [TestMethod]
    public async Task PlansUseCentsAndFlagHighestTierAsDefault()
    {
        var service = CreateService(new FakeMaxioClient());

        var plans = await service.GetPlansAsync(CancellationToken.None);

        Assert.AreEqual(2, plans.Count);
        var pro = plans.Single(p => p.Handle == "pro");
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("1 month", pro.Interval);
        Assert.IsTrue(pro.IsDefault);
        Assert.IsFalse(plans.Single(p => p.Handle == "basic").IsDefault);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedWithoutCallingMaxioCreate()
    {
        var maxio = new FakeMaxioClient();
        var service = CreateService(maxio);

        await Assert.ThrowsExceptionAsync<SubscriptionPlanNotFoundException>(() =>
            service.SubscribeAsync(Reference, "missing", CancellationToken.None));

        Assert.AreEqual(0, maxio.CreateSubscriptionCalls);
    }

    private static SubscriptionService CreateService(FakeMaxioClient maxio) => new(
        maxio,
        new MaxioSettings { ApiKey = "not-a-real-key", Subdomain = "site", ProductFamilyHandle = "family" },
        new SubscriptionIdempotencyLock(),
        NullLogger<SubscriptionService>.Instance);

    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly List<MaxioProduct> _products = new()
        {
            new MaxioProduct { Id = 1, Handle = "pro", Name = "Pro", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
            new MaxioProduct { Id = 2, Handle = "basic", Name = "Basic", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" }
        };
        private MaxioCustomer? _customer;
        private MaxioSubscription? _subscription;

        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }
        public MaxioSubscriptionCreate? LastCreate { get; private set; }

        public Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string idOrHandle, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(_products);

        public Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(int productId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MaxioPricePoint>>(Array.Empty<MaxioPricePoint>());

        public Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken ct) =>
            Task.FromResult(_customer);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate request, CancellationToken ct)
        {
            CreateCustomerCalls++;
            _customer = new MaxioCustomer { Id = 10, Reference = request.Reference, Email = request.Email };
            return Task.FromResult(_customer);
        }

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct) =>
            Task.FromResult(_subscription is not null && _subscription.Reference == reference ? _subscription : null);

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate request, CancellationToken ct)
        {
            CreateSubscriptionCalls++;
            LastCreate = request;
            _subscription = new MaxioSubscription
            {
                Id = 123,
                State = "active",
                Reference = request.Reference,
                Currency = "USD",
                CurrentPeriodEndsAt = "2027-01-01T00:00:00Z",
                Product = _products.Single(p => p.Id == request.ProductId),
                Customer = _customer
            };
            return Task.FromResult(_subscription);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(int customerId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MaxioSubscription>>(_subscription is null
                ? Array.Empty<MaxioSubscription>()
                : new[] { _subscription });

        public Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken ct) =>
            Task.FromResult(_subscription);
    }
}
