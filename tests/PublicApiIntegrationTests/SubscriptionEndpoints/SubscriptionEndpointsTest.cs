using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task PlansAreRestrictedToConfiguredFamily()
    {
        var (factory, client, _) = CreateClient();
        using (factory)
        using (client)
        {
            Authorize(client);
            var response = await client.GetAsync("/api/subscription-plans");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var plans = document.RootElement.GetProperty("plans");
            Assert.AreEqual(2, plans.GetArrayLength());
        }
    }

    [TestMethod]
    public async Task EndpointsRequireJwtAuthentication()
    {
        var (factory, client, _) = CreateClient();
        using (factory)
        using (client)
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);

            var content = new StringContent("{\"planHandle\":\"pro-plan\"}", Encoding.UTF8, "application/json");
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/subscriptions", content)).StatusCode);
        }
    }

    [TestMethod]
    public async Task DoubleSubscribeCreatesOneCustomerAndOneSubscription()
    {
        var (factory, client, fake) = CreateClient();
        using (factory)
        using (client)
        {
            Authorize(client);
            var content = new StringContent("{\"planHandle\":\"pro-plan\"}", Encoding.UTF8, "application/json");

            var first = await client.PostAsync("/api/subscriptions", content);
            Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
            var firstBody = await Deserialize(first);
            Assert.IsTrue(firstBody.GetProperty("created").GetBoolean());
            Assert.AreEqual("active", firstBody.GetProperty("subscription").GetProperty("state").GetString());
            Assert.AreEqual(299, firstBody.GetProperty("subscription").GetProperty("price").GetDecimal());

            var second = await client.PostAsync("/api/subscriptions", content);
            Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
            var secondBody = await Deserialize(second);
            Assert.IsFalse(secondBody.GetProperty("created").GetBoolean());
            Assert.AreEqual(
                firstBody.GetProperty("subscription").GetProperty("id").GetInt32(),
                secondBody.GetProperty("subscription").GetProperty("id").GetInt32());

            Assert.AreEqual(1, fake.CreateCustomerCalls);
            Assert.AreEqual(1, fake.CreateSubscriptionCalls);

            var mine = await client.GetAsync("/api/my-subscriptions");
            Assert.AreEqual(HttpStatusCode.OK, mine.StatusCode);
            using var mineBody = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
            Assert.AreEqual(1, mineBody.RootElement.GetProperty("subscriptions").GetArrayLength());
        }
    }

    [TestMethod]
    public async Task UnknownPlanReturnsNotFound()
    {
        var (factory, client, fake) = CreateClient();
        using (factory)
        using (client)
        {
            Authorize(client);
            var content = new StringContent("{\"planHandle\":\"not-in-family\"}", Encoding.UTF8, "application/json");
            var response = await client.PostAsync("/api/subscriptions", content);

            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
            Assert.AreEqual(0, fake.CreateCustomerCalls);
        }
    }

    [TestMethod]
    public async Task SubscriptionsAreIsolatedPerUser()
    {
        var (factory, client, fake) = CreateClient();
        using (factory)
        using (client)
        {
            Authorize(client, ApiTokenHelper.GetNormalUserToken());
            var content = new StringContent("{\"planHandle\":\"basic-plan\"}", Encoding.UTF8, "application/json");
            Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsync("/api/subscriptions", content)).StatusCode);

            Authorize(client, ApiTokenHelper.GetAdminUserToken());
            var mine = await client.GetAsync("/api/my-subscriptions");
            using var body = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
            Assert.AreEqual(0, body.RootElement.GetProperty("subscriptions").GetArrayLength());
            Assert.AreEqual(1, fake.CreateCustomerCalls);
        }
    }

    private static (WebApplicationFactory<Program> Factory, HttpClient Client, FakeMaxioClient Fake) CreateClient()
    {
        var fake = new FakeMaxioClient();
        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Maxio:ApiKey"] = "integration-test-key",
                        ["Maxio:Subdomain"] = "integration-test-site",
                        ["Maxio:ProductFamilyHandle"] = "test-family"
                    }));

                builder.ConfigureTestServices(services => services.AddSingleton<IMaxioClient>(fake));
            });

        // Use an HTTPS base address: the app redirects HTTP, and HttpClient drops the
        // Authorization header when following the scheme-switch redirect.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        return (factory, client, fake);
    }

    private static void Authorize(HttpClient client, string? token = null)
    {
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
    }

    private static async Task<JsonElement> Deserialize(HttpResponseMessage response)
    {
        var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return document.RootElement.Clone();
    }
}
