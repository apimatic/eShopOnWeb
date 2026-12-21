using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Integrations.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTest
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static HttpClient _client = null!;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        _factory = new SubscriptionTestFactory();
        var options = new WebApplicationFactoryClientOptions
        {
            // The harness sets ASPNETCORE_URLS with an HTTPS port; asking for HTTPS up front
            // avoids the HTTP->HTTPS redirect that would strip the bearer header.
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        };
        _client = _factory.CreateClient(options);

        // Use the API's own token endpoint so the test exercises the same JWT the app issues.
        using var authClient = _factory.CreateClient(options);
        var credentials = new StringContent(
            JsonSerializer.Serialize(new
            {
                username = "demouser@microsoft.com",
                password = Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.DEFAULT_PASSWORD
            }),
            Encoding.UTF8,
            "application/json");
        var authResponse = await authClient.PostAsync("api/authenticate", credentials);
        authResponse.EnsureSuccessStatusCode();
        var auth = (await authResponse.Content.ReadAsStringAsync())
            .FromJson<Microsoft.eShopWeb.PublicApi.AuthEndpoints.AuthenticateResponse>();
        Assert.IsTrue(auth!.Result, "Test user should be able to authenticate");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task AnonymousCallerIsRejected()
    {
        using var anonymous = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        var response = await anonymous.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task PlansAreReturnedFromTheConfiguredFamily()
    {
        var response = await _client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<SubscriptionPlanListResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.Plans.Count);
        CollectionAssert.Contains(model.Plans.ConvertAll(p => p.Handle), "eshop-pro");
        Assert.AreEqual(299m, model.Plans.Find(p => p.Handle == "eshop-pro")!.Price);
    }

    [TestMethod]
    public async Task SubscribeIsIdempotentAndAppearsInMySubscriptions()
    {
        var body = new StringContent(
            JsonSerializer.Serialize(new { planHandle = "eshop-pro" }),
            Encoding.UTF8,
            "application/json");

        var first = await _client.PostAsync("api/subscriptions", body);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsNotNull(created);
        Assert.IsTrue(created.Created);
        Assert.AreEqual("eshop-pro", created.Subscription.PlanHandle);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.IsNotNull(created.Subscription.NextBillingDate);
        Assert.AreEqual(
            new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            created.Subscription.NextBillingDate!.Value.ToUniversalTime());

        var secondBody = new StringContent(
            JsonSerializer.Serialize(new { planHandle = "eshop-pro" }),
            Encoding.UTF8,
            "application/json");
        var second = await _client.PostAsync("api/subscriptions", secondBody);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var repeated = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsNotNull(repeated);
        Assert.IsFalse(repeated.Created);
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription.Id);
        Assert.AreEqual(created.Subscription.Reference, repeated.Subscription.Reference);

        var listed = await _client.GetAsync("api/my-subscriptions");
        listed.EnsureSuccessStatusCode();
        var list = (await listed.Content.ReadAsStringAsync()).FromJson<MySubscriptionListResponse>();
        Assert.IsNotNull(list);
        Assert.AreEqual(1, list.Subscriptions.Count);
        Assert.AreEqual(created.Subscription.Id, list.Subscriptions[0].Id);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejected()
    {
        var body = new StringContent(
            JsonSerializer.Serialize(new { planHandle = "not-a-plan" }),
            Encoding.UTF8,
            "application/json");

        var response = await _client.PostAsync("api/subscriptions", body);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    private sealed class SubscriptionTestFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-only-not-a-secret",
                ["Maxio:Subdomain"] = "test-site",
                ["Maxio:ProductFamilyHandle"] = "test-family"
            }));

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMaxioApiClient>();
                services.AddSingleton<IMaxioApiClient>(new FakeMaxioApiClient());
            });
        }
    }

    /// <summary>In-memory stand-in for the Maxio HTTP boundary; it preserves the
    /// lookup-by-reference behavior that makes subscribe idempotent.</summary>
    private sealed class FakeMaxioApiClient : IMaxioApiClient
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, long> _customers = new();
        private readonly Dictionary<string, MaxioSubscriptionEnvelope> _subscriptions = new();

        public Task<T?> TryGetAsync<T>(string path, CancellationToken cancellationToken = default) where T : class
        {
            lock (_sync)
            {
                return Task.FromResult(Resolve(path) as T);
            }
        }

        public Task<T> GetAsync<T>(string path, CancellationToken cancellationToken = default) where T : class
        {
            lock (_sync)
            {
                return Task.FromResult((T)(Resolve(path)
                    ?? throw new MaxioApiException(404, "Not found")));
            }
        }

        public Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken = default) where T : class
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(body));
            lock (_sync)
            {
                if (path == "customers.json")
                {
                    var reference = json.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                    var id = 100 + _customers.Count;
                    _customers[reference] = id;
                    var customer = new MaxioCustomerEnvelope
                    {
                        Customer = new MaxioCustomer { Id = id, Reference = reference }
                    };
                    return Task.FromResult((T)(object)customer);
                }

                if (path == "subscriptions.json")
                {
                    var subscription = json.RootElement.GetProperty("subscription");
                    var reference = subscription.GetProperty("reference").GetString()!;
                    var handle = subscription.GetProperty("product_handle").GetString()!;
                    var envelope = new MaxioSubscriptionEnvelope
                    {
                        Subscription = new MaxioSubscription
                        {
                            Id = 500 + _subscriptions.Count,
                            Reference = reference,
                            State = "active",
                            ProductPriceInCents = handle == "eshop-pro" ? 29900 : 2900,
                            Product = new MaxioProduct { Handle = handle, Name = handle },
                            Customer = new MaxioCustomer { Id = 100 },
                            CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
                            NextAssessmentAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
                            PaymentCollectionMethod = "remittance"
                        }
                    };
                    _subscriptions[reference] = envelope;
                    return Task.FromResult((T)(object)envelope);
                }

                throw new MaxioApiException(404, "Not found");
            }
        }

        private object? Resolve(string path)
        {
            if (path.StartsWith("product_families/handle:", StringComparison.Ordinal))
            {
                return new List<MaxioProductEnvelope>
                {
                    new() { Product = new MaxioProduct { Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" } },
                    new() { Product = new MaxioProduct { Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" } }
                };
            }

            if (path.StartsWith("customers/lookup.json?", StringComparison.Ordinal))
            {
                var reference = QueryValue(path, "reference");
                return _customers.TryGetValue(reference, out var id)
                    ? new MaxioCustomerEnvelope { Customer = new MaxioCustomer { Id = id, Reference = reference } }
                    : null;
            }

            if (path.StartsWith("subscriptions/lookup.json?", StringComparison.Ordinal))
            {
                var reference = QueryValue(path, "reference");
                return _subscriptions.TryGetValue(reference, out var subscription) ? subscription : null;
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                var customerId = long.Parse(path.Split('/')[1].Split('.')[0]);
                var result = new List<MaxioSubscriptionEnvelope>();
                foreach (var subscription in _subscriptions.Values)
                {
                    if (subscription.Subscription?.Customer?.Id == customerId)
                    {
                        result.Add(subscription);
                    }
                }
                return result;
            }

            return null;
        }

        private static string QueryValue(string path, string key)
        {
            var query = path[(path.IndexOf('?') + 1)..];
            foreach (var pair in query.Split('&'))
            {
                var parts = pair.Split('=', 2);
                if (parts[0] == key)
                {
                    return Uri.UnescapeDataString(parts[1]);
                }
            }
            return string.Empty;
        }
    }
}
