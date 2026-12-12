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
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static (WebApplicationFactory<Program> Factory, FakeMaxio Maxio) CreateApp()
    {
        var maxio = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));
        return (factory, maxio);
    }

    private static HttpClient ClientFor(WebApplicationFactory<Program> factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task Endpoints_RequireAJwt()
    {
        var (factory, maxio) = CreateApp();
        var client = factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" })).StatusCode);
        Assert.AreEqual(0, maxio.Calls.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        var (factory, _) = CreateApp();
        var client = ClientFor(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = await response.Content.ReadFromJsonAsync<ListSubscriptionPlansResponse>(Web);

        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" }, model!.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "eshop-pro").Price);
        Assert.IsFalse(model.IsPartial);
    }

    [TestMethod]
    public async Task Subscribe_HeroFlow_IsIdempotent_AndShowsInMySubscriptions()
    {
        var (factory, maxio) = CreateApp();
        var client = ClientFor(factory, ApiTokenHelper.GetNormalUserToken());

        var created = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var createdModel = await created.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Web);
        Assert.AreEqual("created", createdModel!.Status);
        Assert.AreEqual("eshop-pro", createdModel.Subscription!.PlanHandle);
        Assert.AreEqual("active", createdModel.Subscription.State);
        Assert.AreEqual(299m, createdModel.Subscription.Price);
        Assert.IsNotNull(createdModel.Subscription.NextBillingDate);

        var repeated = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual("already_subscribed", (await repeated.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Web))!.Status);

        var otherPlan = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic-plan" });
        Assert.AreEqual(HttpStatusCode.Conflict, otherPlan.StatusCode);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Web);
        Assert.AreEqual(createdModel.Subscription.Id, mine!.Subscriptions.Single().Id);

        Assert.AreEqual(1, maxio.CallCount("POST /customers.json"));
        Assert.AreEqual(1, maxio.CallCount("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_UnknownOrMissingPlan_IsBadRequest_WithoutWrites()
    {
        var (factory, maxio) = CreateApp();
        var client = ClientFor(factory, ApiTokenHelper.GetAdminUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(0, maxio.Calls.Count(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Subscribe_ProviderRejection_IsUnprocessable_AndReleasesTheClaim()
    {
        var (factory, maxio) = CreateApp();
        maxio.RejectCreatesWith = "No payment method was on file for the $299.00 balance";
        var client = ClientFor(factory, ApiTokenHelper.GetAdminUserToken());

        var rejected = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual((HttpStatusCode)422, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "No payment method was on file");

        // The claim was released: once Maxio accepts, the same shopper can subscribe.
        maxio.RejectCreatesWith = null;
        var accepted = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, accepted.StatusCode);
        Assert.AreEqual(1, maxio.CallCount("POST /customers.json"));
    }
}
