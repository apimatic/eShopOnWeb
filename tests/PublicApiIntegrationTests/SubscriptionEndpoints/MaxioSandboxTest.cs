using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End to end against a real Maxio test site, using the Maxio settings in user-secrets.
/// Runs only when MAXIO_LIVE_TESTS=1. It registers a throwaway shopper and purges what it created.
/// </summary>
[TestClass]
public class MaxioSandboxTest
{
    [TestMethod]
    public async Task SubscribesExactlyOnceAcrossConcurrentRequestsAndInstances()
    {
        if (Environment.GetEnvironmentVariable("MAXIO_LIVE_TESTS") != "1")
        {
            Assert.Inconclusive("Set MAXIO_LIVE_TESTS=1 to run against a Maxio test site.");
        }

        // Two application instances: they share the billing system but no in-process lock.
        using var first = new WebApplicationFactory<Program>();
        using var second = new WebApplicationFactory<Program>();
        var userName = $"livetest-{Guid.NewGuid():N}@example.com";
        try
        {
            var clients = new List<HttpClient>();
            foreach (var application in new[] { first, second })
            {
                clients.Add(await SignInNewShopperAsync(application, userName));
            }

            var plans = await clients[0].GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
            var plan = plans!.SubscriptionPlans.First(p => !p.RequiresPaymentMethod);
            var before = await clients[0].GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
            Assert.AreEqual(0, before!.Subscriptions.Count);

            var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => clients[i % 2].PostAsync("api/subscriptions",
                new StringContent($$"""{"planHandle":"{{plan.Handle}}"}""", Encoding.UTF8, "application/json"))));

            var bodies = new List<CreateSubscriptionResponse>();
            foreach (var response in responses)
            {
                Assert.IsTrue(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
                    await response.Content.ReadAsStringAsync());
                bodies.Add((await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!);
            }

            Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.AreEqual(1, bodies.Select(b => b.Subscription.Id).Distinct().Count());

            var after = await clients[1].GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
            var subscription = after!.Subscriptions.Single();
            Assert.AreEqual(plan.Handle, subscription.PlanHandle);
            Assert.AreEqual(plan.PriceInCents, subscription.PriceInCents);
            Assert.AreEqual("active", subscription.State);
            Assert.IsTrue(subscription.NextBillingDate > DateTimeOffset.UtcNow.AddDays(-1));

            // Once cancelled in Maxio, the shopper can subscribe to the same plan again.
            await CancelAsync(first, subscription.Id);
            var again = await clients[0].PostAsync("api/subscriptions",
                new StringContent($$"""{"planHandle":"{{plan.Handle}}"}""", Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.Created, again.StatusCode, await again.Content.ReadAsStringAsync());

            var history = await clients[0].GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
            CollectionAssert.AreEquivalent(new[] { "active", "canceled" }, history!.Subscriptions.Select(s => s.State).ToArray());
            Assert.IsNull(history.Subscriptions.Single(s => s.State == "canceled").NextBillingDate);
        }
        finally
        {
            await PurgeAsync(first, userName);
        }
    }

    private static async Task<HttpClient> SignInNewShopperAsync(WebApplicationFactory<Program> application, string userName)
    {
        var client = application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using (var scope = application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            if (await users.FindByNameAsync(userName) is null)
            {
                await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
                    AuthorizationConstants.DEFAULT_PASSWORD);
            }
        }

        var authentication = await client.PostAsJsonAsync("api/authenticate",
            new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await authentication.Content.ReadFromJsonAsync<AuthenticateResponse>())!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }

    // "Cancel Subscription" from the spec, standing in for a cancellation made in the Maxio UI.
    private static async Task CancelAsync(WebApplicationFactory<Program> application, int subscriptionId)
    {
        using var maxio = NewMaxioClient(application, out var baseUrl);
        var response = await maxio.DeleteAsync($"{baseUrl}/subscriptions/{subscriptionId}.json");
        response.EnsureSuccessStatusCode();
    }

    private static HttpClient NewMaxioClient(WebApplicationFactory<Program> application, out string baseUrl)
    {
        var options = application.Services.GetRequiredService<IOptions<MaxioOptions>>().Value;
        baseUrl = options.GetBaseUrl().TrimEnd('/');
        var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.RequireApiKey()}:x")));
        return client;
    }

    // Test-site clean-up with "Purge Subscription" from the spec; the application never deletes anything.
    private static async Task PurgeAsync(WebApplicationFactory<Program> application, string userName)
    {
        using var scope = application.Services.CreateScope();
        var billing = scope.ServiceProvider.GetRequiredService<IBillingGateway>();
        var customer = await billing.FindCustomerByReferenceAsync(userName);
        if (customer is null)
        {
            return;
        }

        using var maxio = NewMaxioClient(application, out var baseUrl);

        var subscriptions = await billing.ListSubscriptionsAsync(customer.Id);
        for (var i = 0; i < subscriptions.Count; i++)
        {
            var cascade = i == subscriptions.Count - 1 ? "&cascade[]=customer" : string.Empty;
            var response = await maxio.PostAsync(
                $"{baseUrl}/subscriptions/{subscriptions[i].Id}/purge.json?ack={customer.Id}{cascade}", null);
            response.EnsureSuccessStatusCode();
        }
    }
}
