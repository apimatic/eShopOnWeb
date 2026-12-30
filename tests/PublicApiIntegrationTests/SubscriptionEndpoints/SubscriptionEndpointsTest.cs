using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static (HttpClient Client, FakeMaxio Maxio) CreateClient(string? token)
    {
        var maxio = new FakeMaxio();
        var factory = ProgramTest.CreateFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));
        var client = factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, maxio);
    }

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var (client, maxio) = CreateClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/cancel", null)).StatusCode);
        Assert.AreEqual(0, maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsTheConfiguredFamilysPlans()
    {
        var (client, _) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans", Json);

        Assert.IsFalse(response!.Truncated);
        var pro = response.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
    }

    [TestMethod]
    public async Task SubscribeSwitchAndCancelRoundTrip()
    {
        var (client, maxio) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        // Subscribe — 201 the first time, 200 with the same subscription on a repeat.
        var created = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscribed = (await created.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json))!;
        Assert.IsTrue(subscribed.Created);
        Assert.AreEqual("eshop-pro", subscribed.Subscription.PlanHandle);
        Assert.AreEqual("active", subscribed.Subscription.State);
        Assert.IsNotNull(subscribed.Subscription.NextBillingAt);

        var repeat = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(subscribed.Subscription.Id, (await repeat.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json))!.Subscription.Id);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));

        var id = subscribed.Subscription.Id;
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Json);
        Assert.AreEqual(id, mine!.Subscriptions.Single().Id);

        // Switch
        var switched = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual("basic-plan", (await switched.Content.ReadFromJsonAsync<SubscriptionResponse>(Json))!.Subscription.PlanHandle);

        // Cancel
        var canceled = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, canceled.StatusCode);
        var body = (await canceled.Content.ReadFromJsonAsync<SubscriptionResponse>(Json))!;
        Assert.AreEqual("canceled", body.Subscription.State);
        Assert.IsFalse(body.Subscription.IsActive);
    }

    [TestMethod]
    public async Task UnknownPlanIsABadRequestWithACallerSafeBody()
    {
        var (client, maxio) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "not-offered" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<SubscriptionErrorResponse>(Json))!;
        Assert.AreEqual(400, error.StatusCode);
        StringAssert.Contains(error.Message, "not-offered");
        Assert.AreEqual(0, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task MissingPlanHandleIsABadRequest()
    {
        var (client, _) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsJsonAsync("api/subscriptions", new { });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ProviderOutageIsA503WithoutLeakingInternals()
    {
        var (client, maxio) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        maxio.Intercept = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("HTTP Basic: Access denied.") };

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("maxio.test", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(text.Contains("MaxioAdvancedBilling", StringComparison.Ordinal));
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAMaxioApiKey()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>(ProgramTest.TestMaxioSettings) { ["Maxio:ApiKey"] = "" })));

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
