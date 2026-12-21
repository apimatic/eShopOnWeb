using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    [TestMethod]
    public async Task RepeatedSubscribeReturnsExistingSubscriptionAndDoesNotEnrollTwice()
    {
        var (service, fake, repository) = CreateService();
        var user = new SubscriptionUser("user-1", "user@example.com", "user@example.com");

        var first = await service.SubscribeAsync(user, "pro", CancellationToken.None);
        var second = await service.SubscribeAsync(user, "pro", CancellationToken.None);

        Assert.AreEqual(1, fake.CreateSubscriptionCalls);
        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual("active", second.State);
        Assert.AreEqual(29900, second.PriceInCents);
        Assert.AreEqual(first.NextBillingDate, second.NextBillingDate);
        Assert.AreEqual(1, (await repository.ListAsync(new Microsoft.eShopWeb.ApplicationCore.Specifications.UserSubscriptionsByUserSpec(user.Id))).Count);

        var mine = await service.ListMySubscriptionsAsync(user, CancellationToken.None);
        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual(first.Id, mine[0].Id);
        Assert.AreEqual("pro", mine[0].PlanHandle);
    }

    [TestMethod]
    public async Task DifferentUsersAndPlansGetDistinctSubscriptions()
    {
        var (service, fake, _) = CreateService();
        var user = new SubscriptionUser("user-1", "user@example.com", "user@example.com");
        var other = new SubscriptionUser("user-2", "other@example.com", "other@example.com");

        await service.SubscribeAsync(user, "pro", CancellationToken.None);
        await service.SubscribeAsync(user, "basic", CancellationToken.None);
        await service.SubscribeAsync(other, "pro", CancellationToken.None);
        await service.SubscribeAsync(other, "pro", CancellationToken.None);

        Assert.AreEqual(3, fake.CreateSubscriptionCalls);
        Assert.AreEqual(2, (await service.ListMySubscriptionsAsync(user, CancellationToken.None)).Count);
        Assert.AreEqual(1, (await service.ListMySubscriptionsAsync(other, CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task UnknownPlanThrows()
    {
        var (service, _, _) = CreateService();
        var user = new SubscriptionUser("user-1", "user@example.com", "user@example.com");

        await Assert.ThrowsExceptionAsync<SubscriptionPlanNotFoundException>(() =>
            service.SubscribeAsync(user, "missing", CancellationToken.None));
    }

    private static (SubscriptionService Service, FakeMaxioClient Client, EfRepository<UserSubscription> Repository) CreateService()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new CatalogContext(options);
        var repository = new EfRepository<UserSubscription>(context);
        var fake = new FakeMaxioClient();
        var service = new SubscriptionService(
            fake,
            repository,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new MaxioOptions { ProductFamilyHandle = "family" }),
            NullLogger<SubscriptionService>.Instance);
        return (service, fake, repository);
    }

    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly List<MaxioSubscription> _subscriptions = new();
        private readonly Dictionary<string, MaxioCustomer> _customers = new();

        public int CreateSubscriptionCalls { get; private set; }
        public int CreateCustomerCalls { get; private set; }

        private static readonly List<MaxioProduct> Products = new()
        {
            new MaxioProduct { Id = 1, Handle = "pro", Name = "Pro", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
            new MaxioProduct { Id = 2, Handle = "basic", Name = "Basic", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" }
        };

        public Task<MaxioProductFamily?> GetProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken) =>
            Task.FromResult<MaxioProductFamily?>(new MaxioProductFamily { Id = 7, Handle = handle });

        public Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyIdOrHandle, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);

        public Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_customers.TryGetValue(reference, out var customer) ? customer : null);

        public Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken)
        {
            CreateCustomerCalls++;
            var customer = new MaxioCustomer
            {
                Id = 99 + CreateCustomerCalls,
                Reference = reference,
                Email = email,
                FirstName = firstName,
                LastName = lastName
            };
            _customers[reference] = customer;
            return Task.FromResult(customer);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(int customerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioSubscription>>(
                _subscriptions.Where(s => s.Customer?.Id == customerId).ToList());

        public Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken) =>
            Task.FromResult(_subscriptions.FirstOrDefault(s => s.Id == subscriptionId));

        public Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_subscriptions.FirstOrDefault(s => s.Reference == reference));

        public Task<MaxioSubscription> CreateSubscriptionAsync(int productId, int customerId, string reference, CancellationToken cancellationToken)
        {
            CreateSubscriptionCalls++;
            var subscription = new MaxioSubscription
            {
                Id = 1000 + CreateSubscriptionCalls,
                State = "active",
                Reference = reference,
                Product = Products.First(p => p.Id == productId),
                Customer = _customers.Values.First(c => c.Id == customerId),
                ProductPriceInCents = Products.First(p => p.Id == productId).PriceInCents,
                CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1)
            };
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
