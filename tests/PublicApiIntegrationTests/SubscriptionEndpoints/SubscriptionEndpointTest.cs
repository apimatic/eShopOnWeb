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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTest
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private StubMaxioClient _maxio = null!;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new StubMaxioClient();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                foreach (var descriptor in services
                             .Where(d => d.ServiceType == typeof(IMaxioBillingClient))
                             .ToList())
                {
                    services.Remove(descriptor);
                }

                services.AddSingleton<IMaxioBillingClient>(_maxio);
            });
        });
        // The app redirects HTTP to HTTPS; start on HTTPS so the bearer header
        // is not stripped during the redirect.
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task SubscriptionEndpoints_RequireBearerToken()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);

        var post = new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsync("api/subscriptions", post)).StatusCode);
    }

    [TestMethod]
    public async Task GetPlans_ReturnsPlansFromMaxio()
    {
        SetToken();

        var response = await _client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var plans = json.RootElement.GetProperty("subscriptionPlans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("eshop-pro", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(299m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task GetMySubscriptions_ReturnsEmptyBeforeSubscribing()
    {
        SetToken();

        var response = await _client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, json.RootElement.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task Subscribe_IsIdempotentAndVisibleInMySubscriptions()
    {
        SetToken();

        var first = await PostPlan("eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.IsTrue(firstJson.RootElement.GetProperty("createdNow").GetBoolean());
        var id = firstJson.RootElement.GetProperty("subscription").GetProperty("id").GetInt64();
        Assert.AreEqual("eshop-pro", firstJson.RootElement.GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual("active", firstJson.RootElement.GetProperty("subscription").GetProperty("state").GetString());

        var second = await PostPlan("eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        using var secondJson = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.IsFalse(secondJson.RootElement.GetProperty("createdNow").GetBoolean());
        Assert.AreEqual(id, secondJson.RootElement.GetProperty("subscription").GetProperty("id").GetInt64());
        Assert.AreEqual(1, _maxio.SubscriptionsCreated);

        var mine = await _client.GetAsync("api/my-subscriptions");
        using var mineJson = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        var subscriptions = mineJson.RootElement.GetProperty("subscriptions");
        Assert.AreEqual(1, subscriptions.GetArrayLength());
        Assert.AreEqual(id, subscriptions[0].GetProperty("id").GetInt64());
    }

    [TestMethod]
    public async Task Subscribe_RejectsAnUnknownPlan()
    {
        SetToken();

        var response = await PostPlan("not-a-plan");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _maxio.SubscriptionsCreated);
    }

    private void SetToken()
    {
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    private Task<HttpResponseMessage> PostPlan(string planHandle)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");
        return _client.PostAsync("api/subscriptions", content);
    }

    private sealed class StubMaxioClient : IMaxioBillingClient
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

        public int SubscriptionsCreated { get; private set; }

        public Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioPlan>>(new[] { Plan });

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customers.TryGetValue(reference, out var customer) ? customer : null);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomer customer, CancellationToken cancellationToken = default)
        {
            _customers[customer.Reference] = customer;
            return Task.FromResult(customer);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            var list = _subscriptions.TryGetValue(customerId, out var existing)
                ? existing
                : new List<MaxioSubscription>();
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(list.ToList().AsReadOnly());
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionCommand command, CancellationToken cancellationToken = default)
        {
            SubscriptionsCreated++;
            if (!_subscriptions.TryGetValue(command.CustomerId, out var list))
            {
                list = new List<MaxioSubscription>();
                _subscriptions[command.CustomerId] = list;
            }
            if (list.Any(s => s.Reference == command.SubscriptionReference))
            {
                throw new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." });
            }

            var subscription = new MaxioSubscription
            {
                Id = 5000 + SubscriptionsCreated,
                State = "active",
                Reference = command.SubscriptionReference,
                CustomerId = command.CustomerId,
                PlanHandle = command.ProductHandle,
                PlanName = Plan.Name,
                PriceInCents = Plan.PriceInCents,
                NextBillingAt = DateTimeOffset.Parse("2027-01-01T00:00:00+00:00"),
            };
            list.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
