using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions
{
    /// <summary>
    /// Unit tests for the idempotency rules; no Maxio credentials or network are needed.
    /// </summary>
    [TestClass]
    public class SubscriptionServiceTests
    {
        private const string UserId = "11111111-1111-1111-1111-111111111111";
        private const string Email = "shopper@example.com";
        private const string Plan = "eshop-pro";

        [TestMethod]
        public async Task SubscribeReturnsExistingSubscriptionInsteadOfCreatingAnother()
        {
            var existing = Subscription(42, Plan);
            var maxio = new StubMaxioClient
            {
                SubscriptionByReference = existing,
                CustomerByReference = Customer(7)
            };
            var service = CreateService(maxio);

            var result = await service.SubscribeAsync(UserId, Email, Plan);

            Assert.IsFalse(result.Created);
            Assert.AreEqual(42, result.Subscription.Id);
            Assert.AreEqual(0, maxio.CreateSubscriptionCalls);
            Assert.AreEqual(0, maxio.CreateCustomerCalls);
        }

        [TestMethod]
        public async Task SubscribeReusesExistingCustomer()
        {
            var maxio = new StubMaxioClient
            {
                CustomerByReference = Customer(7),
                CreatedSubscription = Subscription(43, Plan)
            };
            var service = CreateService(maxio);

            var result = await service.SubscribeAsync(UserId, Email, Plan);

            Assert.IsTrue(result.Created);
            Assert.AreEqual(0, maxio.CreateCustomerCalls);
            Assert.AreEqual(1, maxio.CreateSubscriptionCalls);
            Assert.AreEqual(7, maxio.LastCreateSubscriptionCustomerId);
        }

        [TestMethod]
        public async Task SubscribeRecoversFromDuplicateSubmissionByReadingBackTheWinner()
        {
            var maxio = new StubMaxioClient
            {
                CustomerByReference = Customer(7),
                CreatedSubscription = Subscription(44, Plan)
            };
            maxio.ThrowConflictOnFirstSubscriptionCreate = true;
            maxio.SubscriptionByReferenceAfterConflict = Subscription(44, Plan);
            var service = CreateService(maxio);

            var result = await service.SubscribeAsync(UserId, Email, Plan);

            Assert.IsFalse(result.Created);
            Assert.AreEqual(44, result.Subscription.Id);
            Assert.AreEqual(1, maxio.CreateSubscriptionCalls);
        }

        [TestMethod]
        public async Task PlansExcludeArchivedAndCardRequiredProducts()
        {
            var maxio = new StubMaxioClient
            {
                Products = new List<MaxioProduct>
                {
                    Product(Plan, false, null),
                    Product("basic-plan", false, null),
                    Product("archived", false, DateTimeOffset.UtcNow),
                    Product("card-required", true, null)
                }
            };
            var service = CreateService(maxio);

            var plans = await service.GetPlansAsync();

            CollectionAssert.AreEquivalent(new[] { Plan, "basic-plan" }, plans.Select(p => p.Handle).ToArray());
        }

        [TestMethod]
        public async Task MySubscriptionsAreEmptyWhenNoMaxioCustomerExists()
        {
            var service = CreateService(new StubMaxioClient());

            var subscriptions = await service.GetMySubscriptionsAsync(UserId);

            Assert.AreEqual(0, subscriptions.Count);
        }

        private static SubscriptionService CreateService(IMaxioClient maxio) => new(
            maxio,
            Options.Create(new MaxioSettings { ProductFamilyHandle = "test-family" }),
            new SubscriptionGate(),
            NullLogger<SubscriptionService>.Instance);

        private static MaxioProduct Product(string handle, bool requiresCard, DateTimeOffset? archivedAt) => new()
        {
            Id = 1,
            Handle = handle,
            Name = handle,
            PriceInCents = 1000,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = requiresCard,
            ArchivedAt = archivedAt
        };

        private static MaxioCustomer Customer(long id) => new()
        {
            Id = id,
            Reference = $"eshop:{UserId}",
            Email = Email
        };

        private static MaxioSubscription Subscription(long id, string handle) => new()
        {
            Id = id,
            State = "active",
            Reference = $"eshop:{UserId}:{handle}",
            ProductPriceInCents = 29900,
            NextAssessmentAt = DateTimeOffset.UtcNow.AddMonths(1),
            Product = Product(handle, false, null)
        };

        private sealed class StubMaxioClient : IMaxioClient
        {
            public List<MaxioProduct> Products { get; set; } = new() { Product(Plan, false, null) };
            public MaxioCustomer? CustomerByReference { get; set; }
            public MaxioSubscription? SubscriptionByReference { get; set; }
            public MaxioSubscription? SubscriptionByReferenceAfterConflict { get; set; }
            public MaxioSubscription? CreatedSubscription { get; set; }
            public bool ThrowConflictOnFirstSubscriptionCreate { get; set; }
            public int CreateCustomerCalls { get; private set; }
            public int CreateSubscriptionCalls { get; private set; }
            public long LastCreateSubscriptionCustomerId { get; private set; }

            public Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);

            public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
                Task.FromResult(CustomerByReference);

            public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, string uniquenessToken, CancellationToken cancellationToken = default)
            {
                CreateCustomerCalls++;
                var created = new MaxioCustomer { Id = 99, Reference = customer.Reference, Email = customer.Email };
                CustomerByReference = created;
                return Task.FromResult(created);
            }

            public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
            {
                if (CreateSubscriptionCalls > 0 && SubscriptionByReferenceAfterConflict is not null)
                {
                    return SubscriptionByReferenceAfterConflict;
                }

                return await Task.FromResult(SubscriptionByReference);
            }

            public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, string uniquenessToken, CancellationToken cancellationToken = default)
            {
                CreateSubscriptionCalls++;
                LastCreateSubscriptionCustomerId = subscription.CustomerId;
                if (ThrowConflictOnFirstSubscriptionCreate && CreateSubscriptionCalls == 1)
                {
                    using var response = new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("{\"errors\":[\"DuplicatePrevention::DuplicateSubmissionError\"]}")
                    };
                    throw await MaxioApiException.FromResponseAsync(response, cancellationToken);
                }

                return CreatedSubscription ?? Subscription(45, subscription.ProductHandle);
            }

            public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<MaxioSubscription>>(Array.Empty<MaxioSubscription>());
        }
    }
}
