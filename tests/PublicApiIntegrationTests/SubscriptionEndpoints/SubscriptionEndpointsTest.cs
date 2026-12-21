using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void TestInitialize() => _factory = new SubscriptionFactory();

    [TestCleanup]
    public void TestCleanup() => _factory.Dispose();

    [TestMethod]
    public async Task Plans_require_a_bearer_token()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_returns_plans_state_price_and_next_billing_date()
    {
        using var client = AuthenticatedClient();

        var plans = await client.GetFromJsonAsync<PlanList>("/api/subscription-plans");
        Assert.IsNotNull(plans);
        Assert.AreEqual(1, plans!.Plans.Count);
        Assert.AreEqual("eshop-pro", plans.Plans[0].Handle);
        Assert.AreEqual(299m, plans.Plans[0].Price);

        var created = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.IsNotNull(body);
        Assert.IsTrue(body!.Created);
        Assert.AreEqual("Pro Plan", body.Subscription!.PlanName);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.AreEqual(299m, body.Subscription.Price);
        Assert.IsNotNull(body.Subscription.NextBillingAt);
    }

    [TestMethod]
    public async Task Double_subscribe_is_idempotent()
    {
        using var client = AuthenticatedClient();
        var first = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "eshop-pro" });
        var second = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<SubscriptionBody>();
        var secondBody = await second.Content.ReadFromJsonAsync<SubscriptionBody>();
        Assert.IsFalse(secondBody!.Created);
        Assert.AreEqual(firstBody!.Subscription!.Id, secondBody.Subscription!.Id);
    }

    [TestMethod]
    public async Task My_subscriptions_reflect_the_signup()
    {
        using var client = AuthenticatedClient();
        await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "eshop-pro" });

        var response = await client.GetFromJsonAsync<SubscriptionList>("/api/my-subscriptions");
        Assert.IsNotNull(response);
        Assert.AreEqual(1, response!.Subscriptions.Count);
        Assert.AreEqual("eshop-pro", response.Subscriptions[0].PlanHandle);
    }

    [TestMethod]
    public async Task Invalid_requests_are_rejected()
    {
        using var client = AuthenticatedClient();
        var missingPlan = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missingPlan.StatusCode);

        var unknownPlan = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "not-a-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, unknownPlan.StatusCode);
    }

    private HttpClient AuthenticatedClient()
    {
        // Start on https so UseHttpsRedirection does not strip the Authorization header
        // during a cross-port redirect (TestServer/Kestrel test hosts listen on both).
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost/"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private sealed class SubscriptionFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureTestServices(services =>
                services.AddSingleton<SubscriptionState>()
                    .AddScoped<ISubscriptionService, FakeSubscriptionService>());
        }
    }

    private sealed class SubscriptionState
    {
        public SubscriptionDetails? Subscription { get; set; }
    }

    private sealed class FakeSubscriptionService : ISubscriptionService
    {
        private static readonly SubscriptionPlan Plan =
            new("eshop-pro", "Pro Plan", "", 299m, 1, "month", false);

        private readonly SubscriptionState _state;

        public FakeSubscriptionService(SubscriptionState state) => _state = state;

        public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { Plan });

        public Task<SubscriptionResult> SubscribeAsync(
            SubscriptionIdentity user, string planHandle, CancellationToken cancellationToken = default)
        {
            if (!string.Equals(planHandle, Plan.Handle, System.StringComparison.OrdinalIgnoreCase))
            {
                throw new SubscriptionPlanNotFoundException(planHandle);
            }

            var created = _state.Subscription is null;
            _state.Subscription ??= new SubscriptionDetails(
                1, 2, "eshoponweb:user:subscription:eshop-pro", "eshop-pro", "Pro Plan",
                299m, "active", System.DateTimeOffset.UtcNow.AddMonths(1), System.DateTimeOffset.UtcNow.AddMonths(1));
            return Task.FromResult(new SubscriptionResult(_state.Subscription, created));
        }

        public Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
            SubscriptionIdentity user, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionDetails>>(
                _state.Subscription is null ? System.Array.Empty<SubscriptionDetails>() : new[] { _state.Subscription });
    }

    private sealed class PlanList
    {
        public List<PlanBody> Plans { get; set; } = new();
    }

    private sealed class PlanBody
    {
        public string Handle { get; set; } = string.Empty;
        public decimal Price { get; set; }
    }

    private sealed class SubscriptionList
    {
        public List<SubscriptionItem> Subscriptions { get; set; } = new();
    }

    private sealed class SubscriptionBody
    {
        public bool Created { get; set; }
        public SubscriptionItem? Subscription { get; set; }
    }

    private sealed class SubscriptionItem
    {
        public long Id { get; set; }
        public string PlanHandle { get; set; } = string.Empty;
        public string PlanName { get; set; } = string.Empty;
        public decimal Price { get; set; }
        public string State { get; set; } = string.Empty;
        public System.DateTimeOffset? NextBillingAt { get; set; }
    }
}
