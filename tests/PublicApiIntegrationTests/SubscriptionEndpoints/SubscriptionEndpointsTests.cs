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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Endpoint-level tests for the Maxio subscription billing surface. The billing service
/// is replaced with an in-memory fake so the HTTP contract (routing, authentication,
/// status codes, payload shape) is verified without calling Maxio.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTests
{
    private const string ProPlanHandle = "eshop-pro";

    private static WebApplicationFactory<Program> _application = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                var existing = services.FirstOrDefault(
                    descriptor => descriptor.ServiceType == typeof(IMaxioBillingService));
                if (existing != null)
                {
                    services.Remove(existing);
                }

                services.AddSingleton<IMaxioBillingService>(new FakeMaxioBillingService());

                services.PostConfigure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(
                    Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme,
                    options =>
                    {
                        options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
                        {
                            OnAuthenticationFailed = context =>
                            {
                                Console.WriteLine($"DIAG auth failed: {context.Exception.GetType().Name}: {context.Exception.Message}");
                                return Task.CompletedTask;
                            },
                            OnTokenValidated = context =>
                            {
                                Console.WriteLine($"DIAG token ok: {context.SecurityToken?.ValidFrom}");
                                return Task.CompletedTask;
                            }
                        };
                    });
            });
        });
    }

    [TestMethod]
    public async Task SubscriptionPlans_WithoutToken_IsUnauthorized()
    {
        using var client = _application.CreateClient();

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnsConfiguredPlans()
    {
        using var client = CreateAuthenticatedClient();

        var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var plans = document.RootElement.GetProperty("subscriptionPlans");
        Assert.IsTrue(plans.GetArrayLength() >= 1);

        var pro = plans.EnumerateArray().Single(plan => plan.GetProperty("handle").GetString() == ProPlanHandle);
        Assert.AreEqual("Pro Plan", pro.GetProperty("name").GetString());
        Assert.AreEqual(29900, pro.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(299.0m, pro.GetProperty("price").GetDecimal());
        Assert.AreEqual(1, pro.GetProperty("interval").GetInt32());
        Assert.AreEqual("month", pro.GetProperty("intervalUnit").GetString());
    }

    [TestMethod]
    public async Task Subscribe_CreatesSubscription_AndSecondCallIsIdempotent()
    {
        using var client = CreateAuthenticatedClient();

        var first = await client.PostAsync("/api/subscriptions", PlanContent());
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);

        long firstSubscriptionId;
        using (var firstDocument = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            var root = firstDocument.RootElement;
            Assert.IsFalse(root.GetProperty("alreadySubscribed").GetBoolean());
            var subscription = root.GetProperty("subscription");
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(ProPlanHandle, subscription.GetProperty("productHandle").GetString());
            Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt64());
            Assert.IsNotNull(subscription.GetProperty("currentPeriodEndsAt"));
            firstSubscriptionId = subscription.GetProperty("id").GetInt64();
        }

        var second = await client.PostAsync("/api/subscriptions", PlanContent());
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

        using var secondDocument = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var secondRoot = secondDocument.RootElement;
        Assert.IsTrue(secondRoot.GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(firstSubscriptionId, secondRoot.GetProperty("subscription").GetProperty("id").GetInt64());
    }

    [TestMethod]
    public async Task Subscribe_WithoutProductHandle_IsBadRequest()
    {
        using var client = CreateAuthenticatedClient();
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_WithoutToken_IsUnauthorized()
    {
        using var client = _application.CreateClient();
        using var content = PlanContent();

        var response = await client.PostAsync("/api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsSubscriptionsOfAuthenticatedUser()
    {
        using var client = CreateAuthenticatedClient();

        await client.PostAsync("/api/subscriptions", PlanContent());

        var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var subscriptions = document.RootElement.GetProperty("subscriptions");
        var subscription = subscriptions.EnumerateArray()
            .Single(item => item.GetProperty("productHandle").GetString() == ProPlanHandle);
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(ProPlanHandle, subscription.GetProperty("productHandle").GetString());
    }

    [TestMethod]
    public async Task MySubscriptions_WithoutToken_IsUnauthorized()
    {
        using var client = _application.CreateClient();

        var response = await client.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static HttpContent PlanContent() =>
        new StringContent($"{{\"productHandle\":\"{ProPlanHandle}\"}}", Encoding.UTF8, "application/json");

    private static HttpClient CreateAuthenticatedClient()
    {
        var client = _application.CreateClient();

        // The host redirects HTTP to HTTPS. Talk HTTPS directly: on the redirected request
        // the Authorization header does not survive, which would masquerade as an
        // unauthenticated caller.
        var httpsAddress = _application.Server.Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()
            ?.Addresses
            .FirstOrDefault(address => address.StartsWith("https://", StringComparison.Ordinal));
        if (httpsAddress != null)
        {
            client.BaseAddress = new Uri(httpsAddress);
        }

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private sealed class FakeMaxioBillingService : IMaxioBillingService
    {
        private readonly Dictionary<string, MaxioSubscription> _subscriptions = new();

        public Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioSubscriptionPlan>>(new List<MaxioSubscriptionPlan>
            {
                new(101, "Pro Plan", ProPlanHandle, null, 29900, 1, "month", false, false),
                new(102, "Basic Plan", "basic-plan", null, 2900, 1, "month", false, false)
            });

        public Task<MaxioSubscriptionOutcome> SubscribeAsync(MaxioCustomerIdentity identity, string productHandle, CancellationToken cancellationToken = default)
        {
            var key = $"{identity.Reference}|{productHandle}";
            if (_subscriptions.TryGetValue(key, out var existing))
            {
                return Task.FromResult(new MaxioSubscriptionOutcome(existing, Created: false));
            }

            var now = DateTimeOffset.UtcNow;
            var created = new MaxioSubscription(
                900,
                "active",
                productHandle,
                productHandle == ProPlanHandle ? "Pro Plan" : "Basic Plan",
                productHandle == ProPlanHandle ? 29900 : 2900,
                1,
                "month",
                now.AddDays(30),
                now.AddDays(30),
                now,
                now);

            _subscriptions[key] = created;
            return Task.FromResult(new MaxioSubscriptionOutcome(created, Created: true));
        }

        public Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(MaxioCustomerIdentity identity, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioSubscription>>(
                _subscriptions
                    .Where(entry => entry.Key.StartsWith(identity.Reference + "|", StringComparison.Ordinal))
                    .Select(entry => entry.Value)
                    .ToList());
    }
}