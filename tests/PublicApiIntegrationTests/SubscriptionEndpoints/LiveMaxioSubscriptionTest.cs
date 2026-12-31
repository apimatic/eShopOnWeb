using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end run against a real Maxio sandbox, using the Maxio settings from user-secrets or the
/// environment. Skipped unless MAXIO_LIVE_TESTS=1. Creates a throwaway user and purges it afterwards.
/// </summary>
[TestClass]
public class LiveMaxioSubscriptionTest
{
    [TestMethod]
    [TestCategory("Live")]
    public async Task ADoubleClickingNewShopperGetsExactlyOneSubscription()
    {
        if (Environment.GetEnvironmentVariable("MAXIO_LIVE_TESTS") != "1")
        {
            Assert.Inconclusive("Set MAXIO_LIVE_TESTS=1 to run against the configured Maxio sandbox.");
        }

        using var factory = new WebApplicationFactory<Program>();
        var client = factory.CreateClient();
        var settings = factory.Services.GetRequiredService<IOptions<MaxioSettings>>().Value;
        var userName = $"live-{Guid.NewGuid():N}@example.com";

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded);
        }

        var login = await client.PostAsJsonAsync("api/authenticate",
            new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await ReadAsync(login))["token"]!.GetValue<string>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            var plans = (await ReadAsync(await client.GetAsync("api/subscription-plans")))["plans"]!.AsArray();
            // The dearest plan that needs no card, so that the no-payment-details signup is exercised.
            var plan = plans.Last(p => !p!["requiresPaymentMethod"]!.GetValue<bool>())!["handle"]!.GetValue<string>();

            var responses = await Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan })));

            var statuses = responses.Select(r => r.StatusCode).ToList();
            Assert.AreEqual(1, statuses.Count(s => s == HttpStatusCode.Created), string.Join(",", statuses));
            Assert.AreEqual(4, statuses.Count(s => s == HttpStatusCode.OK), string.Join(",", statuses));

            var mine = (await ReadAsync(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray();
            var subscription = mine.Single()!;
            Assert.AreEqual(plan, subscription["planHandle"]!.GetValue<string>());
            Assert.AreEqual("active", subscription["state"]!.GetValue<string>());
            Assert.IsTrue(subscription["priceInCents"]!.GetValue<long>() > 0);
            Assert.IsNotNull(subscription["nextBillingAt"]);
            Console.WriteLine(subscription.ToJsonString());
        }
        finally
        {
            await PurgeAsync(settings, userName);
        }
    }

    // Sandbox-only cleanup, using the specification's "Purge Subscription" operation.
    private static async Task PurgeAsync(MaxioSettings settings, string reference)
    {
        using var maxio = new HttpClient();
        maxio.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x")));

        var lookup = await maxio.GetAsync(settings.BuildUri($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}"));
        if (!lookup.IsSuccessStatusCode) return;

        var customerId = (await ReadAsync(lookup))["customer"]!["id"]!.GetValue<int>();
        var list = await maxio.GetAsync(settings.BuildUri($"customers/{customerId}/subscriptions.json"));
        foreach (var item in JsonNode.Parse(await list.Content.ReadAsStringAsync())!.AsArray())
        {
            var id = item!["subscription"]!["id"]!.GetValue<int>();
            var purge = await maxio.PostAsync(
                settings.BuildUri($"subscriptions/{id}/purge.json?ack={customerId}&cascade[]=customer"), null);
            Console.WriteLine($"Purged subscription {id}: {(int)purge.StatusCode}");
        }
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }
}
