using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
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
/// End-to-end check against a real Maxio test site, using the PublicApi user-secrets. Runs only when
/// MAXIO_SANDBOX_TESTS=1. It registers a new user, so every run exercises customer and subscription
/// creation, and cancels the subscriptions afterwards. The customer record stays on the test site.
/// </summary>
[TestClass]
public class MaxioSandboxTest
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ConcurrentSubscribeCreatesExactlyOneCustomerAndSubscription()
    {
        if (Environment.GetEnvironmentVariable("MAXIO_SANDBOX_TESTS") != "1")
        {
            Assert.Inconclusive("Set MAXIO_SANDBOX_TESTS=1 to run against the Maxio sandbox");
        }

        using var application = new WebApplicationFactory<Program>();
        var client = application.CreateClient();
        var userName = $"sandbox-{Guid.NewGuid():N}@example.com";
        const string password = "Sandbox@Test1";
        using (var scope = application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, password);
            Assert.IsTrue(result.Succeeded);
        }

        var login = await client.PostAsJsonAsync("api/authenticate", new { username = userName, password });
        var token = (await ReadAsync(login)).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var plans = (await ReadAsync(await client.GetAsync("api/subscription-plans"))).GetProperty("plans");
        var plan = plans.EnumerateArray().First(p => !p.GetProperty("requiresPaymentMethod").GetBoolean());
        var body = new { planHandle = plan.GetProperty("handle").GetString() };

        try
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => client.PostAsJsonAsync("api/subscriptions", body)));

            Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));

            var mine = (await ReadAsync(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
            Assert.AreEqual(1, mine.GetArrayLength());
            Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
            Assert.AreEqual(plan.GetProperty("priceInCents").GetInt64(), mine[0].GetProperty("priceInCents").GetInt64());
            Assert.IsTrue(mine[0].GetProperty("nextBillingDate").GetDateTimeOffset() > DateTimeOffset.UtcNow);
            TestContext.WriteLine($"{userName}: {mine[0]}");
        }
        finally
        {
            await CancelSubscriptionsAsync(application, userName);
        }
    }

    // Test clean-up only: the application itself does not offer cancellation.
    private static async Task CancelSubscriptionsAsync(WebApplicationFactory<Program> application, string reference)
    {
        using var scope = application.Services.CreateScope();
        var gateway = scope.ServiceProvider.GetRequiredService<IBillingGateway>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
        var customer = await gateway.FindCustomerAsync(reference, default);
        if (customer is null) return;

        using var http = new HttpClient { BaseAddress = options.GetBaseAddress() };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x")));
        foreach (var subscription in await gateway.ListSubscriptionsAsync(customer.Id, default))
        {
            (await http.DeleteAsync($"subscriptions/{subscription.Id}.json")).EnsureSuccessStatusCode();
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, content);
        return JsonDocument.Parse(content).RootElement;
    }
}
