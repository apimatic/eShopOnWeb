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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Username = "demouser@microsoft.com";

    [TestMethod]
    public async Task RealAuthenticationAndNamedClientUseIsolatedHost()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        var token = await AuthenticateAsync(client);
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));

        var factory = app.Services.GetRequiredService<IHttpClientFactory>();
        using var maxio = factory.CreateClient("Maxio");
        using var response = await maxio.GetAsync("https://subscription-test.invalid/site.json");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(app.Maxio.Requests.Contains("Maxio GET /site.json"));
        using var other = factory.CreateClient("unexpected-client");
        using var blocked = await other.GetAsync("https://subscription-test.invalid/site.json");
        Assert.AreEqual(HttpStatusCode.BadGateway, blocked.StatusCode);
    }

    [TestMethod]
    public async Task AnonymousRequestsAreDenied()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        using var plans = await client.GetAsync("/api/subscription-plans");
        using var create = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic", firstName = "Demo", lastName = "User" });
        using var list = await client.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, create.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        await AssertNoSecretsAsync(plans);
        await AssertNoSecretsAsync(create);
        await AssertNoSecretsAsync(list);
        Assert.AreEqual(0, app.Maxio.Requests.Length, "Anonymous requests must not reach Maxio.");
    }

    [TestMethod]
    public async Task AuthenticatedUserCanSeePlans()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        var token = await AuthenticateAsync(client);
        using var response = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await AssertNoSecretsAsync(response, token);
        using var json = JsonDocument.Parse(body);
        Assert.AreEqual(JsonValueKind.Array, json.RootElement.ValueKind);
        Assert.AreEqual(1, json.RootElement.GetArrayLength());
        var plan = json.RootElement[0];
        Assert.AreEqual("basic", plan.GetProperty("handle").GetString());
        Assert.AreEqual("Basic", plan.GetProperty("name").GetString());
        Assert.AreEqual(2900, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(1, plan.GetProperty("interval").GetInt32());
        Assert.AreEqual("month", plan.GetProperty("intervalUnit").GetString());
        Assert.AreEqual("USD", plan.GetProperty("currency").GetString());
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio GET /site.json");
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio GET /product_families/handle:family/products.json");
    }

    [TestMethod]
    public async Task BaseUrlOverridePreservesHostAndPathPrefix()
    {
        using var app = new SubscriptionTestApplication();
        using var overridden = app.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:BaseUrl"] = "https://proxy.example/proxy-prefix/" })));
        using var client = overridden.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await AuthenticateAsync(client);
        using var response = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("proxy.example", app.Maxio.LastHost);
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio GET /proxy-prefix/site.json");
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio GET /proxy-prefix/product_families/handle:family/products.json");
    }

    [TestMethod]
    public async Task ProviderFailureDoesNotExposeCredentials()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        var token = await AuthenticateAsync(client);
        app.Maxio.ReturnSensitiveFailure = true;

        using var response = await client.GetAsync("/api/subscription-plans");
        Assert.IsFalse(response.IsSuccessStatusCode, "A provider failure must not appear successful.");
        var body = await AssertNoSecretsAsync(response, token);
        Assert.IsTrue(app.Maxio.Requests.Length > 0, "The provider failure must be exercised.");
        if (!string.IsNullOrEmpty(app.Maxio.LastAuthorization))
            Assert.IsFalse(body.Contains(app.Maxio.LastAuthorization, StringComparison.Ordinal), "Response exposed the provider authorization header.");
    }

    [TestMethod]
    public async Task SubscribeAndListReturnsTheSameSubscription()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        var token = await AuthenticateAsync(client);

        using var emptyResponse = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, emptyResponse.StatusCode);
        using (var empty = JsonDocument.Parse(await AssertNoSecretsAsync(emptyResponse, token)))
        {
            Assert.AreEqual(JsonValueKind.Array, empty.RootElement.ValueKind);
            Assert.AreEqual(0, empty.RootElement.GetArrayLength());
        }

        using var response = await CreateSubscriptionAsync(client);
        Assert.IsTrue(response.IsSuccessStatusCode, $"Subscription creation returned {(int)response.StatusCode}.");
        using var created = JsonDocument.Parse(await AssertNoSecretsAsync(response, token));
        var createdId = AssertSubscription(created.RootElement);

        using var listResponse = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, listResponse.StatusCode);
        using var list = JsonDocument.Parse(await AssertNoSecretsAsync(listResponse, token));
        Assert.AreEqual(JsonValueKind.Array, list.RootElement.ValueKind);
        Assert.AreEqual(1, list.RootElement.GetArrayLength());
        Assert.AreEqual(createdId, AssertSubscription(list.RootElement[0]));
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio GET /customers/lookup.json");
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio POST /customers.json");
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio POST /subscriptions.json");
        CollectionAssert.Contains(app.Maxio.Requests, "Maxio GET /customers/1/subscriptions.json");
        Assert.AreEqual(1, app.Maxio.SubscriptionIds.Length);
    }

    [TestMethod]
    public async Task OldTokenCannotAccessRecreatedUsername()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        await AuthenticateAsync(client);
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var original = await users.FindByNameAsync(Username);
            Assert.IsNotNull(original);
            Assert.IsTrue((await users.DeleteAsync(original)).Succeeded);
            Assert.IsTrue((await users.CreateAsync(new ApplicationUser { UserName = Username, Email = Username }, AuthorizationConstants.DEFAULT_PASSWORD)).Succeeded);
        }
        using var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AnotherUserCannotSeeTheFirstUsersSubscriptions()
    {
        using var app = new SubscriptionTestApplication();
        using var first = NewClient(app);
        await AuthenticateAsync(first);
        using var created = await CreateSubscriptionAsync(first);
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = "other@example.com", Email = "other@example.com" }, AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded);
        }
        using var other = NewClient(app);
        using var login = await other.PostAsJsonAsync("/api/authenticate", new { username = "other@example.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        using var loginJson = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginJson.RootElement.GetProperty("token").GetString());
        using var response = await other.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var list = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, list.RootElement.GetArrayLength());
    }

    [TestMethod]
    public async Task ArchivedPlanRetryReturnsExistingSubscription()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        await AuthenticateAsync(client);
        using var firstResponse = await CreateSubscriptionAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, firstResponse.StatusCode);
        using var first = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        app.Maxio.ProductArchived = true;
        using var retryResponse = await CreateSubscriptionAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, retryResponse.StatusCode);
        using var retry = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(AssertSubscription(first.RootElement), AssertSubscription(retry.RootElement));
        Assert.AreEqual(1, app.Maxio.SubscriptionIds.Length);
    }

    [TestMethod]
    public async Task CanceledSubscriptionIsNotReportedAsAReenrollment()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        await AuthenticateAsync(client);
        using var first = await CreateSubscriptionAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        app.Maxio.SubscriptionState = "canceled";
        using var retry = await CreateSubscriptionAsync(client);
        Assert.AreEqual(HttpStatusCode.Conflict, retry.StatusCode);
        using var listResponse = await client.GetAsync("/api/my-subscriptions");
        using var list = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        Assert.AreEqual("canceled", list.RootElement[0].GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, list.RootElement[0].GetProperty("nextBillingDate").ValueKind);
    }

    [TestMethod]
    public async Task ProductlessSubscriptionDoesNotBreakAccountList()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        await AuthenticateAsync(client);
        using var first = await CreateSubscriptionAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        app.Maxio.Productless = true;
        using var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var list = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Null, list.RootElement[0].GetProperty("productHandle").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, list.RootElement[0].GetProperty("priceInCents").ValueKind);
    }

    [TestMethod]
    public async Task ConcurrentFirstSubmissionsCreateOnlyOneSubscription()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        await AuthenticateAsync(client);
        var responses = await Task.WhenAll(CreateSubscriptionAsync(client), CreateSubscriptionAsync(client));
        try
        {
            Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.OK));
            using var first = JsonDocument.Parse(await responses[0].Content.ReadAsStringAsync());
            using var second = JsonDocument.Parse(await responses[1].Content.ReadAsStringAsync());
            Assert.AreEqual(AssertSubscription(first.RootElement), AssertSubscription(second.RootElement));
            Assert.AreEqual(1, app.Maxio.SubscriptionIds.Length);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task RepeatedConcurrentSubmissionsRemainConsistentWithProvider()
    {
        using var app = new SubscriptionTestApplication();
        using var client = NewClient(app);
        var token = await AuthenticateAsync(client);

        // A retry of the same customer and plan must return the original subscription.
        using var initial = await CreateSubscriptionAsync(client);
        Assert.IsTrue(initial.IsSuccessStatusCode, $"Subscription creation returned {(int)initial.StatusCode}.");
        using var initialJson = JsonDocument.Parse(await AssertNoSecretsAsync(initial, token));
        var initialId = AssertSubscription(initialJson.RootElement);
        var responses = await Task.WhenAll(CreateSubscriptionAsync(client), CreateSubscriptionAsync(client));
        try
        {
            var ids = new[] { initialId, "", "" };
            for (var i = 0; i < responses.Length; i++)
            {
                Assert.IsTrue(responses[i].IsSuccessStatusCode, $"Repeated submission returned {(int)responses[i].StatusCode}.");
                using var json = JsonDocument.Parse(await AssertNoSecretsAsync(responses[i], token));
                ids[i + 1] = AssertSubscription(json.RootElement);
            }
            using var listResponse = await client.GetAsync("/api/my-subscriptions");
            Assert.AreEqual(HttpStatusCode.OK, listResponse.StatusCode);
            using var list = JsonDocument.Parse(await AssertNoSecretsAsync(listResponse, token));
            Assert.AreEqual(JsonValueKind.Array, list.RootElement.ValueKind);
            var listedIds = list.RootElement.EnumerateArray().Select(AssertSubscription).ToArray();
            Assert.AreEqual(1, listedIds.Length, "Retries must not create additional subscriptions.");
            Assert.AreEqual(1, ids.Distinct().Count(), "Every retry must return the same subscription.");
            CollectionAssert.AreEquivalent(app.Maxio.SubscriptionIds.Select(id => id.ToString()).ToArray(), listedIds);
            foreach (var id in ids) CollectionAssert.Contains(listedIds, id);
            Assert.AreEqual(1, app.Maxio.Requests.Count(r => r == "Maxio POST /customers.json"));
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    private static HttpClient NewClient(SubscriptionTestApplication app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        BaseAddress = new Uri("https://localhost")
    });

    private static async Task<string> AuthenticateAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username = Username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "The real authentication endpoint must succeed.");
        using var json = JsonDocument.Parse(await AssertNoSecretsAsync(response));
        Assert.IsTrue(json.RootElement.GetProperty("result").GetBoolean());
        var token = json.RootElement.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token!;
    }

    private static Task<HttpResponseMessage> CreateSubscriptionAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic", firstName = "Demo", lastName = "User" });

    private static string AssertSubscription(JsonElement subscription)
    {
        Assert.AreEqual(JsonValueKind.Object, subscription.ValueKind);
        var id = subscription.GetProperty("id").ToString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(id));
        Assert.AreEqual("basic", subscription.GetProperty("productHandle").GetString());
        Assert.AreEqual("Basic", subscription.GetProperty("productName").GetString());
        Assert.AreEqual(2900, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("USD", subscription.GetProperty("currency").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(DateTimeOffset.Parse(MaxioStub.NextBillingDate), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        Assert.AreEqual(1, subscription.GetProperty("interval").GetInt32());
        Assert.AreEqual("month", subscription.GetProperty("intervalUnit").GetString());
        return id;
    }

    private static async Task<string> AssertNoSecretsAsync(HttpResponseMessage response, string? token = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        var basicCredential = Convert.ToBase64String(Encoding.UTF8.GetBytes(SubscriptionTestApplication.ApiKey + ":"));
        var maxioBasicCredential = Convert.ToBase64String(Encoding.UTF8.GetBytes(SubscriptionTestApplication.ApiKey + ":X"));
        foreach (var secret in new[] { SubscriptionTestApplication.ApiKey, basicCredential, maxioBasicCredential, AuthorizationConstants.DEFAULT_PASSWORD, token })
        {
            if (!string.IsNullOrEmpty(secret))
                Assert.IsFalse(body.Contains(secret, StringComparison.Ordinal), "Response exposed a credential.");
        }
        return body;
    }
}
