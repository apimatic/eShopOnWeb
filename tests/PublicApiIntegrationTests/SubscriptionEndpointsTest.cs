using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

/// <summary>
/// End-to-end tests of the subscription routes with a deterministic, in-memory
/// stand-in for Maxio (no credentials and no sandbox state required).
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task PlansRequireJwtAndAreReturnedForAuthenticatedUser()
    {
        using var factory = CreateFactory();
        var anonymous = factory.CreateClient();
        anonymous.BaseAddress = new Uri("https://localhost/");
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("api/subscription-plans")).StatusCode);

        var client = AuthenticatedClient(factory);
        var response = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var handles = document.RootElement.GetProperty("plans").EnumerateArray()
            .Select(plan => plan.GetProperty("handle").GetString()).ToList();
        CollectionAssert.Contains(handles, "test-plan");
    }

    [TestMethod]
    public async Task SubscribeIsIdempotentAndAppearsInMySubscriptions()
    {
        using var factory = CreateFactory();
        var fake = (FakeMaxioClient)factory.Services.GetRequiredService<IMaxioClient>();
        var client = AuthenticatedClient(factory);
        var payload = new StringContent("{\"productHandle\":\"test-plan\"}", System.Text.Encoding.UTF8, "application/json");

        var first = await client.PostAsync("api/subscriptions", payload);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        using var firstDocument = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var id = firstDocument.RootElement.GetProperty("subscription").GetProperty("id").GetString();
        Assert.AreEqual(2900, firstDocument.RootElement.GetProperty("subscription").GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("active", firstDocument.RootElement.GetProperty("subscription").GetProperty("state").GetString());
        Assert.IsTrue(firstDocument.RootElement.GetProperty("createdNewSubscription").GetBoolean());

        var second = await client.PostAsync("api/subscriptions", new StringContent("{\"productHandle\":\"test-plan\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        using var secondDocument = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.AreEqual(id, secondDocument.RootElement.GetProperty("subscription").GetProperty("id").GetString());
        Assert.IsFalse(secondDocument.RootElement.GetProperty("createdNewSubscription").GetBoolean());
        Assert.AreEqual(1, fake.CustomersCreated);
        Assert.AreEqual(1, fake.SubscriptionsCreated);

        var mine = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mine.StatusCode);
        using var mineDocument = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        var subscriptions = mineDocument.RootElement.GetProperty("subscriptions").EnumerateArray().ToList();
        Assert.AreEqual(1, subscriptions.Count);
        Assert.AreEqual(id, subscriptions[0].GetProperty("id").GetString());
        Assert.IsTrue(subscriptions[0].TryGetProperty("nextBillingAt", out _));
    }

    private static WebApplicationFactory<Program> CreateFactory()
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "test-site",
                ["Maxio:ProductFamilyHandle"] = "test-family"
            }));
            builder.ConfigureTestServices(services => services.AddSingleton<IMaxioClient>(sp =>
                new FakeMaxioClient(sp.GetRequiredService<IConfiguration>()["Maxio:ProductFamilyHandle"] ?? "test-family")));
        });
    }

    private static HttpClient AuthenticatedClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        // The TestServer's default HTTP base address is redirected to HTTPS, which
        // strips the Authorization header; use HTTPS directly as in production.
        client.BaseAddress = new Uri("https://localhost/");
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly MaxioProduct _plan;

        public FakeMaxioClient(string familyHandle)
        {
            _plan = new MaxioProduct
            {
            Id = JsonSerializer.SerializeToElement(7126957),
            Handle = "test-plan",
            Name = "Basic Plan",
            PriceInCents = JsonSerializer.SerializeToElement(2900),
            Interval = JsonSerializer.SerializeToElement(1),
            IntervalUnit = "month",
            RequireCreditCard = JsonSerializer.SerializeToElement(false),
            ProductFamily = new MaxioProductFamily { Handle = familyHandle }
            };
        }

        private readonly Dictionary<string, MaxioCustomer> _customers = new();
        private readonly Dictionary<string, MaxioSubscription> _subscriptions = new();

        public int CustomersCreated { get; private set; }
        public int SubscriptionsCreated { get; private set; }

        public Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { _plan });

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
            => Task.FromResult(_customers.TryGetValue(reference, out var customer) ? customer : null);

        public Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email, string uniquenessToken, CancellationToken cancellationToken)
        {
            CustomersCreated++;
            var customer = new MaxioCustomer
            {
                Id = JsonSerializer.SerializeToElement(1001),
                Reference = reference,
                Email = email,
                FirstName = firstName,
                LastName = lastName
            };
            _customers[reference] = customer;
            return Task.FromResult(customer);
        }

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
            => Task.FromResult(_subscriptions.TryGetValue(reference, out var subscription) ? subscription : null);

        public Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, string customerId, string reference, string uniquenessToken, CancellationToken cancellationToken)
        {
            SubscriptionsCreated++;
            var subscription = new MaxioSubscription
            {
                Id = JsonSerializer.SerializeToElement(2001),
                Reference = reference,
                State = "active",
                CurrentPeriodEndsAt = "2030-01-01T00:00:00Z",
                PaymentCollectionMethod = "remittance",
                Product = _plan,
                Customer = _customers.Values.Single()
            };
            _subscriptions[reference] = subscription;
            return Task.FromResult(subscription);
        }

        public Task<MaxioSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken)
            => Task.FromResult(_subscriptions.Values.FirstOrDefault(item => item.IdText == subscriptionId));

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(string customerId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<MaxioSubscription>>(_subscriptions.Values.ToList());
    }
}
