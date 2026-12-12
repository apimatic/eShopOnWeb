using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static (HttpClient Client, FakeMaxio Fake, WebApplicationFactory<Program> Factory) CreateHost()
    {
        var fake = new FakeMaxio().WithDefaultCatalog();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ProductFamilyHandle", FakeMaxio.FamilyHandle);
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => fake));
        });
        return (factory.CreateClient(), fake, factory);
    }

    private static HttpClient WithUser(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var (client, _, factory) = CreateHost();
        using (factory)
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })).StatusCode);
        }
    }

    [TestMethod]
    public async Task SubscribeFlowCreatesOnceAndIsReflectedInMySubscriptions()
    {
        var (client, fake, factory) = CreateHost();
        using (factory)
        {
            WithUser(client, ApiTokenHelper.GetNormalUserToken());

            var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans", Json);
            Assert.IsTrue(plans!.IsComplete);
            Assert.AreEqual(299m, plans.Plans.Single(p => p.Handle == "pro").Price);

            var empty = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Json);
            Assert.AreEqual(0, empty!.Subscriptions.Count);

            var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
            Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
            var created = await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json);
            Assert.IsTrue(created!.Created);
            Assert.AreEqual("active", created.Subscription.State);
            Assert.AreEqual("pro", created.Subscription.PlanHandle);
            Assert.AreEqual(299m, created.Subscription.Price);
            Assert.IsNotNull(created.Subscription.NextBillingAt);

            var repeats = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })));
            foreach (var repeat in repeats)
            {
                Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
                var body = await repeat.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json);
                Assert.AreEqual(created.Subscription.Id, body!.Subscription.Id);
                Assert.IsFalse(body.Created);
            }

            var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Json);
            Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);
            Assert.AreEqual(1, fake.CountRequests("POST /customers.json"));
            Assert.AreEqual(1, fake.CountRequests("POST /subscriptions.json"));
        }
    }

    [TestMethod]
    public async Task InvalidAndConflictingRequestsMapToClientErrors()
    {
        var (client, _, factory) = CreateHost();
        using (factory)
        {
            WithUser(client, ApiTokenHelper.GetAdminUserToken());

            Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "unknown" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);

            Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" })).StatusCode);
            var conflict = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
            Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
            StringAssert.Contains(await conflict.Content.ReadAsStringAsync(), "basic");
        }
    }

    [TestMethod]
    public async Task ProviderRefusalIsA422WithTheProviderErrors()
    {
        var (client, fake, factory) = CreateHost();
        using (factory)
        {
            fake.NextSubscriptionCreateFault = FakeMaxio.CreateFault.Reject422;
            WithUser(client, ApiTokenHelper.GetNormalUserToken());

            var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method");
        }
    }
}
