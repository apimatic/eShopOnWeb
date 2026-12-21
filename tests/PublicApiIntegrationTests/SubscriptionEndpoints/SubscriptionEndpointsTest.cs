using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionsEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private FakeMaxioClient _maxio = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new FakeMaxioClient();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IMaxioClient>();
                services.AddSingleton<IMaxioClient>(_maxio);
                services.Configure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "test-site";
                    options.ProductFamilyHandle = "test-family";
                });
            }));
        _client = _factory.CreateClient();
        // Use the HTTPS base address so UseHttpsRedirection does not strip the bearer token.
        _client.BaseAddress = new Uri("https://localhost/");
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task Plans_require_authentication()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        var response = await _client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Plans_are_returned_for_authenticated_shopper()
    {
        var response = await _client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = await ReadJson<SubscriptionPlansResponseStub>(response);
        Assert.AreEqual(2, model.Plans.Count);
        Assert.IsTrue(model.Plans.Any(plan => plan.Handle == "plan-pro"));
        Assert.IsFalse(model.Plans.Any(plan => plan.Handle == "archived-plan"));
        Assert.IsFalse(model.Plans.Any(plan => plan.Handle == "card-only-plan"));
    }

    [TestMethod]
    public async Task Subscribe_is_idempotent_and_updates_account()
    {
        var first = await Subscribe("plan-pro");
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var firstModel = await ReadJson<CreateSubscriptionResponse>(first);
        Assert.IsTrue(firstModel.Created);
        Assert.IsNotNull(firstModel.Subscription);
        Assert.AreEqual("active", firstModel.Subscription!.State);
        Assert.IsNotNull(firstModel.Subscription.NextBillingDate);
        Assert.AreEqual(1, _maxio.CreatedCustomers);
        Assert.AreEqual(1, _maxio.CreatedSubscriptions);

        var second = await Subscribe("plan-pro");
        var secondModel = await ReadJson<CreateSubscriptionResponse>(second);
        Assert.IsFalse(secondModel.Created);
        Assert.AreEqual(firstModel.Subscription!.Id, secondModel.Subscription!.Id);
        Assert.AreEqual(1, _maxio.CreatedCustomers);
        Assert.AreEqual(1, _maxio.CreatedSubscriptions);

        var mine = await _client.GetAsync("api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        var mineModel = await ReadJson<MySubscriptionsResponseStub>(mine);
        Assert.AreEqual(1, mineModel.Subscriptions.Count);
        Assert.AreEqual("plan-pro", mineModel.Subscriptions[0].PlanHandle);
    }

    [TestMethod]
    public async Task Unknown_plan_returns_not_found()
    {
        var response = await Subscribe("no-such-plan");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _maxio.CreatedSubscriptions);
    }

    private Task<HttpResponseMessage> Subscribe(string planHandle)
        => _client.PostAsync("api/subscriptions",
            new StringContent(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json"));

    private static async Task<T> ReadJson<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new InvalidOperationException("Empty response.");
    }

    // Local shapes avoid coupling the assertions to response base-class internals.
    private sealed class SubscriptionPlansResponseStub
    {
        public List<SubscriptionPlanDto> Plans { get; set; } = new();
    }

    private sealed class MySubscriptionsResponseStub
    {
        public List<SubscriptionDto> Subscriptions { get; set; } = new();
    }

    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly Dictionary<int, MaxioCustomer> _customers = new();
        private readonly Dictionary<int, MaxioSubscription> _subscriptions = new();

        public int CreatedCustomers { get; private set; }
        public int CreatedSubscriptions { get; private set; }

        public Task<IReadOnlyList<MaxioProduct>> ListSubscriptionPlansAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<MaxioProduct> products = new List<MaxioProduct>
            {
                new()
                {
                    Id = 1, Handle = "plan-pro", Name = "Pro Plan", PriceInCents = 29900,
                    Interval = 1, IntervalUnit = "month", ProductFamily = new MaxioProductFamily { Handle = "test-family" }
                },
                new()
                {
                    Id = 2, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900,
                    Interval = 1, IntervalUnit = "month", ProductFamily = new MaxioProductFamily { Handle = "test-family" }
                },
                new()
                {
                    Id = 3, Handle = "archived-plan", Name = "Old Plan", ArchivedAt = DateTimeOffset.UtcNow,
                    ProductFamily = new MaxioProductFamily { Handle = "test-family" }
                },
                new()
                {
                    Id = 4, Handle = "card-only-plan", Name = "Card Only", RequireCreditCard = true,
                    ProductFamily = new MaxioProductFamily { Handle = "test-family" }
                }
            };
            return Task.FromResult(products);
        }

        public Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
            => Task.FromResult(_customers.Values.FirstOrDefault(customer => customer.Reference == reference));

        public Task<MaxioCustomer> CreateCustomerAsync(string reference, string? email, CancellationToken cancellationToken)
        {
            var customer = new MaxioCustomer { Id = 100 + CreatedCustomers++, Reference = reference, Email = email };
            _customers.Add(customer.Id, customer);
            return Task.FromResult(customer);
        }

        public Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
            => Task.FromResult(_subscriptions.Values.FirstOrDefault(subscription => subscription.Reference == reference));

        public Task<MaxioSubscription> CreateSubscriptionAsync(
            int customerId, string productHandle, string reference, CancellationToken cancellationToken)
        {
            var product = new MaxioProduct
            {
                Id = 1, Handle = productHandle, Name = productHandle, PriceInCents = 29900,
                Interval = 1, IntervalUnit = "month", ProductFamily = new MaxioProductFamily { Handle = "test-family" }
            };
            var subscription = new MaxioSubscription
            {
                Id = 1000 + CreatedSubscriptions++,
                Reference = reference,
                State = "active",
                Product = product,
                Customer = _customers[customerId],
                NextAssessmentAt = DateTimeOffset.UtcNow.AddMonths(1),
                CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1)
            };
            _subscriptions.Add(subscription.Id, subscription);
            return Task.FromResult(subscription);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
        {
            IReadOnlyList<MaxioSubscription> matches = _subscriptions.Values
                .Where(subscription => subscription.Customer?.Id == customerId)
                .ToList();
            return Task.FromResult(matches);
        }
    }
}
