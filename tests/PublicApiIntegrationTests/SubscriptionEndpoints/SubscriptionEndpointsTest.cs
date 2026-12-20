using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task Plans_require_a_bearer_token()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Plans_are_returned_for_an_authenticated_shopper()
    {
        using var client = CreateClient();
        await AuthorizeAsync(client);

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        var plans = document.RootElement.GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("eshop-pro", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(299m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task Subscribe_returns_plan_price_state_and_next_billing_date()
    {
        using var client = CreateClient();
        await AuthorizeAsync(client);
        var content = new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json");

        var response = await client.PostAsync("api/subscriptions", content);

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        var subscription = document.RootElement.GetProperty("subscription");
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("Pro Plan", subscription.GetProperty("planName").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.IsTrue(subscription.TryGetProperty("nextBillingDate", out _));
    }

    [TestMethod]
    public async Task Subscribe_rejects_a_missing_plan_handle()
    {
        using var client = CreateClient();
        await AuthorizeAsync(client);
        var content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await client.PostAsync("api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task My_subscriptions_are_scoped_to_the_caller()
    {
        using var client = CreateClient();
        await AuthorizeAsync(client);

        var response = await client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        Assert.AreEqual(1, document.RootElement.GetProperty("subscriptions").GetArrayLength());
    }

    private static HttpClient CreateClient()
    {
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IMaxioBillingService>();
                services.AddSingleton<IMaxioBillingService, StubBillingService>();
            }))
            .CreateClient();

        // The app redirects HTTP to HTTPS; request HTTPS directly so the test client
        // does not drop the Authorization header while following that redirect.
        client.BaseAddress = new Uri("https://localhost/");
        return client;
    }

    private static async Task AuthorizeAsync(HttpClient client)
    {
        var credentials = JsonSerializer.Serialize(new
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var response = await client.PostAsync(
            "api/authenticate",
            new StringContent(credentials, Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = document.RootElement.GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private sealed class StubBillingService : IMaxioBillingService
    {
        private static readonly SubscriptionPlan Plan = new(
            "eshop-pro", "Pro Plan", "Monthly", 299m, 1, "month", null, null, null, null,
            false, "Default", "eshop-subscribe");

        private static readonly SubscriptionDetails Subscription = new(
            1, "eshop-web:demouser@microsoft.com:eshop-pro", "active", "eshop-pro", "Pro Plan",
            299m, 1, "month", "Default", new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2029, 12, 1, 0, 0, 0, TimeSpan.Zero), 42);

        public Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { Plan });

        public Task<SubscriptionDetails> SubscribeAsync(SubscriptionOwner owner, string planHandle, CancellationToken cancellationToken = default)
            => Task.FromResult(Subscription);

        public Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(SubscriptionOwner owner, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SubscriptionDetails>>(new[] { Subscription });
    }
}
