using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end check against a real Maxio test site, using the Maxio settings from PublicApi user secrets.
/// Opt in with MAXIO_LIVE_TESTS=1. Uses throwaway shoppers and purges their billing records afterwards.
/// </summary>
[TestClass]
[TestCategory("Live")]
public class LiveMaxioSubscriptionTest
{
    private const string Password = "Pass@word1";

    [TestMethod]
    public async Task SubscribesExactlyOnceUnderConcurrentRequests()
    {
        if (Environment.GetEnvironmentVariable("MAXIO_LIVE_TESTS") != "1")
        {
            Assert.Inconclusive("Set MAXIO_LIVE_TESTS=1 to run against a Maxio test site.");
        }

        // Two factories stand in for two application instances that share nothing but Maxio.
        using var first = new WebApplicationFactory<Program>();
        using var second = new WebApplicationFactory<Program>();
        var singleInstanceShopper = $"live-{Guid.NewGuid():N}@example.com";
        var twoInstanceShopper = $"live-{Guid.NewGuid():N}@example.com";

        try
        {
            var client = await SignInAsync(first, singleInstanceShopper);

            var plans = (await GetAsync(client, "api/subscription-plans")).GetProperty("subscriptionPlans")
                .EnumerateArray().Where(p => !p.GetProperty("requiresPaymentMethod").GetBoolean()).ToList();
            var wanted = Environment.GetEnvironmentVariable("MAXIO_LIVE_PLAN_HANDLE");
            var plan = wanted is null ? plans.Last() : plans.Single(p => p.GetProperty("handle").GetString() == wanted);
            var handle = plan.GetProperty("handle").GetString()!;

            Assert.AreEqual(0, (await GetAsync(client, "api/my-subscriptions")).GetProperty("subscriptions").GetArrayLength());

            var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync(client, handle)));

            Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created), Describe(responses));
            Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK), Describe(responses));

            var mine = (await GetAsync(client, "api/my-subscriptions")).GetProperty("subscriptions").EnumerateArray().Single();
            Assert.AreEqual(handle, mine.GetProperty("planHandle").GetString());
            Assert.AreEqual(plan.GetProperty("priceInCents").GetInt64(), mine.GetProperty("priceInCents").GetInt64());
            Assert.AreEqual("active", mine.GetProperty("state").GetString());
            Assert.IsTrue(mine.GetProperty("nextBillingDate").GetDateTimeOffset() > DateTimeOffset.UtcNow);
            Console.WriteLine(mine.ToString());

            var onFirst = await SignInAsync(first, twoInstanceShopper);
            var onSecond = await SignInAsync(second, twoInstanceShopper);

            var split = await Task.WhenAll(SubscribeAsync(onFirst, handle), SubscribeAsync(onSecond, handle),
                SubscribeAsync(onFirst, handle), SubscribeAsync(onSecond, handle));

            Console.WriteLine(Describe(split));
            Assert.IsTrue(split.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict),
                Describe(split));
            Assert.AreEqual(1,
                (await GetAsync(onFirst, "api/my-subscriptions")).GetProperty("subscriptions").GetArrayLength());
        }
        finally
        {
            await PurgeAsync(first, singleInstanceShopper);
            await PurgeAsync(first, twoInstanceShopper);
        }
    }

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> application, string userName)
    {
        var client = application.CreateClient();
        using (var scope = application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            if (await users.FindByNameAsync(userName) is null)
            {
                var created = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, Password);
                Assert.IsTrue(created.Succeeded);
            }
        }

        var response = await client.PostAsJsonAsync("api/authenticate", new { username = userName, password = Password });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string Describe(IEnumerable<HttpResponseMessage> responses) =>
        "Statuses: " + string.Join(", ", responses.Select(r => (int)r.StatusCode));

    /// <summary>Removes the shopper's subscriptions and customer. Maxio only allows this on test sites.</summary>
    private static async Task PurgeAsync(WebApplicationFactory<Program> application, string reference)
    {
        var settings = application.Services.GetRequiredService<IOptions<MaxioSettings>>().Value;
        using var maxio = new HttpClient { BaseAddress = settings.ResolveBaseAddress() };
        maxio.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:X")));

        var lookup = await maxio.GetAsync($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}");
        if (!lookup.IsSuccessStatusCode) return;

        var customerId = (await lookup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("customer").GetProperty("id").GetInt64();
        var subscriptions = await maxio.GetFromJsonAsync<JsonElement>($"customers/{customerId}/subscriptions.json");
        foreach (var item in subscriptions.EnumerateArray())
        {
            var id = item.GetProperty("subscription").GetProperty("id").GetInt64();
            var purged = await maxio.PostAsync($"subscriptions/{id}/purge.json?ack={customerId}", null);
            Console.WriteLine($"Purged subscription {id}: {(int)purged.StatusCode}");
        }

        var deleted = await maxio.DeleteAsync($"customers/{customerId}.json");
        Console.WriteLine($"Deleted customer {customerId}: {(int)deleted.StatusCode}");
    }
}
