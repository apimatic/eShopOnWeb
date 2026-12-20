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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private static WebApplicationFactory<Program> _application = null!;
    private HttpClient _client = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISubscriptionService>();
                services.AddSingleton<ISubscriptionService, FakeSubscriptionService>();
            });
        });
    }

    [TestInitialize]
    public void TestInitialize()
    {
        _client = _application.CreateClient();
        // Avoid UseHttpsRedirection() dropping the Authorization header on a followed redirect.
        _client.BaseAddress = new Uri("https://localhost");
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestMethod]
    public async Task SubscriptionPlans_RequiresAuthentication()
    {
        using var anonymous = _application.CreateClient();
        var response = await anonymous.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnsConfiguredPlans()
    {
        var response = await _client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync();
        var payload = JsonSerializer.Deserialize<SubscriptionPlanListResponse>(body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.IsNotNull(payload);
        Assert.AreEqual(2, payload.Plans.Count);
        Assert.IsTrue(payload.Plans.Any(p => p.ProductHandle == "eshop-pro"));
    }

    [TestMethod]
    public async Task Subscribe_IsIdempotentAndListedInMySubscriptions()
    {
        var request = new StringContent(JsonSerializer.Serialize(new { planHandle = "eshop-pro" }),
            Encoding.UTF8, "application/json");

        var first = await _client.PostAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var firstPayload = await Read<CreateSubscriptionResponse>(first);
        Assert.IsTrue(firstPayload.Created);
        Assert.AreEqual("active", firstPayload.Subscription.State);
        Assert.IsNotNull(firstPayload.Subscription.NextBillingDate);

        // The same double-click request must not enroll the shopper twice.
        var second = await _client.PostAsync("api/subscriptions",
            new StringContent(JsonSerializer.Serialize(new { planHandle = "eshop-pro" }),
                Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var secondPayload = await Read<CreateSubscriptionResponse>(second);
        Assert.IsFalse(secondPayload.Created);
        Assert.AreEqual(firstPayload.Subscription.Id, secondPayload.Subscription.Id);

        var list = await Read<MySubscriptionListResponse>(await _client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, list.Subscriptions.Count);
        Assert.AreEqual(firstPayload.Subscription.Id, list.Subscriptions[0].Id);
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlanReturnsNotFound()
    {
        var response = await _client.PostAsync("api/subscriptions",
            new StringContent(JsonSerializer.Serialize(new { planHandle = "missing" }),
                Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    /// <summary>
    /// Stands in for the Maxio-backed service so these endpoint tests never need credentials
    /// or network access. Idempotency semantics are mirrored here; the real implementation is
    /// exercised end-to-end against the sandbox separately.
    /// </summary>
    private sealed class FakeSubscriptionService : ISubscriptionService
    {
        private readonly Dictionary<string, SubscriptionDto> _subscriptions = new();

        private readonly IReadOnlyList<SubscriptionPlanDto> _plans = new List<SubscriptionPlanDto>
        {
            new() { ProductId = 1, ProductHandle = "eshop-pro", PlanName = "Pro Plan", PricePointId = 10, PriceInCents = 29900 },
            new() { ProductId = 2, ProductHandle = "basic-plan", PlanName = "Basic Plan", PricePointId = 20, PriceInCents = 2900 }
        };

        public Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_plans);

        public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
            string planHandle, CancellationToken cancellationToken)
        {
            var plan = _plans.FirstOrDefault(p => p.ProductHandle == planHandle);
            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException(planHandle);
            }

            var key = $"{user.Id}:{planHandle}";
            if (_subscriptions.TryGetValue(key, out var existing))
            {
                return Task.FromResult((existing, false));
            }

            var subscription = new SubscriptionDto
            {
                Id = _subscriptions.Count + 1,
                ProductHandle = plan.ProductHandle,
                PlanName = plan.PlanName,
                PricePointId = plan.PricePointId,
                PricePointName = "Original",
                PriceInCents = plan.PriceInCents,
                State = "active",
                PaymentCollectionMethod = "remittance",
                NextBillingDate = DateTimeOffset.UtcNow.AddMonths(1)
            };
            _subscriptions[key] = subscription;
            return Task.FromResult((subscription, true));
        }

        public Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(ApplicationUser user,
            CancellationToken cancellationToken) =>
            Task.FromResult((IReadOnlyList<SubscriptionDto>)_subscriptions.Values.ToList());
    }
}
