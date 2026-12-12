using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi host whose Maxio client talks to <see cref="FakeMaxio"/> instead of the network.</summary>
internal sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    public HttpClient ClientFor(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}

[TestClass]
public class SubscriptionEndpointsTests
{
    private static StringContent Subscribe(string planHandle) =>
        new($"{{\"planHandle\":\"{planHandle}\"}}", Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAuthentication(string method, string route)
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClient();

        var response = method == "GET" ? await client.GetAsync(route) : await client.PostAsync(route, Subscribe("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsNonArchivedPlansOfConfiguredFamily()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;

        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299.00m, model.Plans[1].Price);
        Assert.AreEqual("month", model.Plans[1].IntervalUnit);
        Assert.IsFalse(model.Truncated);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.PostAsync("api/subscriptions", Subscribe("eshop-pro"))));
        var models = await Task.WhenAll(responses.Select(async r => (await r.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!));

        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK),
            string.Join(", ", responses.Select(r => r.StatusCode)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, models.Select(m => m.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, factory.Maxio.SubscriptionsCreated);

        var subscription = models[0].Subscription;
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual(299.00m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);

        // A later repeat is a success too, and still writes nothing.
        var repeat = await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task DroppedConnectionAfterProviderActedIsReportedAsSuccess()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.DropConnectionAfterSubscriptionWrite = true;
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Subscribe("basic-plan"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("basic-plan", model.Subscription.PlanHandle);
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"), "the SDK must not resend the subscription POST");
        Assert.AreEqual(1, factory.Maxio.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyWrite()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var archived = await client.PostAsync("api/subscriptions", Subscribe("old-plan"));
        var unknown = await client.PostAsync("api/subscriptions", Subscribe("no-such-plan"));

        Assert.AreEqual(HttpStatusCode.BadRequest, archived.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(0, factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ProviderRefusalSurfacesAsUnprocessableEntity()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.RejectSubscriptionWith = "No payment method was on file";
        var client = factory.ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(body, "No payment method was on file");
        Assert.AreEqual(0, factory.Maxio.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task MySubscriptionsReflectsTheProviderRecordAndNeverCreatesACustomer()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.ClientFor(ApiTokenHelper.GetAdminUserToken());

        var before = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, before.Subscriptions.Count);
        Assert.AreEqual(0, factory.Maxio.CustomerCount);

        (await client.PostAsync("api/subscriptions", Subscribe("basic-plan"))).EnsureSuccessStatusCode();
        (await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"))).EnsureSuccessStatusCode();

        var after = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, after.Subscriptions.Select(s => s.PlanHandle).ToArray());
        Assert.AreEqual(1, factory.Maxio.CustomerCount);
    }

    [TestMethod]
    public void SettingsValidatorNamesMissingKeysWithoutEchoingValues()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = "site-x" });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
        Assert.IsFalse(result.FailureMessage.Contains("site-x"));
    }
}
