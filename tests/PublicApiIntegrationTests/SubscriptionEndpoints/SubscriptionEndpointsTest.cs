using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static (WebApplicationFactory<Program> Factory, FakeMaxio Maxio) CreateApp(Action<MaxioOptions>? configure = null)
    {
        var maxio = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
                if (configure is not null)
                {
                    services.PostConfigure(configure);
                }
            }));
        return (factory, maxio);
    }

    private static HttpClient ClientFor(WebApplicationFactory<Program> factory, string userName)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName));
        return client;
    }

    private static string NewUser() => $"shopper-{Guid.NewGuid():N}@test.local";

    private static StringContent SubscribeBody(string plan) =>
        new(JsonSerializer.Serialize(new { planHandle = plan }), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var (factory, _) = CreateApp();
        var client = factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"))).StatusCode);
    }

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamily()
    {
        var (factory, maxio) = CreateApp();
        var response = await ClientFor(factory, NewUser()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadJson(response);
        var handles = json.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, handles);
        Assert.IsFalse(json.GetProperty("isPartial").GetBoolean());
        var pro = json.GetProperty("plans").EnumerateArray().Single(p => p.GetProperty("handle").GetString() == "eshop-pro");
        Assert.AreEqual(299m, pro.GetProperty("price").GetDecimal());

        // The family comes from Maxio:ProductFamilyHandle and the host from Maxio:BaseUrl, verbatim.
        var request = maxio.Requests.First();
        Assert.AreEqual("maxio.test.invalid", request.Uri.Host);
        Assert.AreEqual("/product_families/handle:test-family/products.json", Uri.UnescapeDataString(request.Uri.AbsolutePath));
    }

    [TestMethod]
    public async Task PlanListingStoppedByThePageCapIsMarkedPartial()
    {
        var (factory, maxio) = CreateApp(o => { o.PlanPageSize = 3; o.MaxPlanPages = 2; });
        maxio.EndlessProductPageSize = 3; // a provider that never signals the end

        var json = await ReadJson(await ClientFor(factory, NewUser()).GetAsync("api/subscription-plans"));

        Assert.IsTrue(json.GetProperty("isPartial").GetBoolean());
        Assert.AreEqual(6, json.GetProperty("plans").GetArrayLength());
        Assert.AreEqual(2, maxio.Count(HttpMethod.Get, "/product_families/handle%3Atest-family/products.json"));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndShowsItInMySubscriptions()
    {
        var (factory, maxio) = CreateApp();
        var user = NewUser();
        var client = ClientFor(factory, user);

        var response = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var json = await ReadJson(response);
        Assert.AreEqual("created", json.GetProperty("status").GetString());
        var sub = json.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", sub.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, sub.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", sub.GetProperty("state").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T07:30:04+05:00"), sub.GetProperty("nextBillingDate").GetDateTimeOffset());

        // The create carries a deterministic reference and an invoice-style collection method (no card on file).
        var create = maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/subscriptions.json");
        var sent = JsonDocument.Parse(create.Body!).RootElement.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", sent.GetProperty("product_handle").GetString());
        Assert.AreEqual("eshop-sub-" + user, sent.GetProperty("reference").GetString());
        Assert.AreEqual("remittance", sent.GetProperty("payment_collection_method").GetString());

        var mine = await ReadJson(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual("eshop-pro", mine.GetProperty("subscriptions")[0].GetProperty("planHandle").GetString());
    }

    [TestMethod]
    public async Task StatementBasedSitesUseInvoiceCollection()
    {
        var (factory, maxio) = CreateApp();
        maxio.RelationshipInvoicing = false;

        var response = await ClientFor(factory, NewUser()).PostAsync("api/subscriptions", SubscribeBody("basic-plan"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var create = maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/subscriptions.json");
        Assert.AreEqual("invoice", JsonDocument.Parse(create.Body!).RootElement.GetProperty("subscription")
            .GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task DoubleClickCreatesExactlyOneCustomerAndSubscription()
    {
        var (factory, maxio) = CreateApp();
        maxio.SubscriptionCreateDelay = TimeSpan.FromMilliseconds(300);
        var client = ClientFor(factory, NewUser());

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro")),
            client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro")),
            client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict or HttpStatusCode.OK));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));

        // A later repeat is answered from the existing subscription without another write.
        var repeat = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("already_subscribed", (await ReadJson(repeat)).GetProperty("status").GetString());
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ExistingSubscriptionAtProviderIsAdoptedNotDuplicated()
    {
        // e.g. the in-memory store was wiped by a restart
        var (factory, maxio) = CreateApp();
        var user = NewUser();
        maxio.SeedSubscription("eshop-" + user, "eshop-sub-" + user, "eshop-pro");

        var response = await ClientFor(factory, user).PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(0, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedWithoutTouchingMaxioWrites()
    {
        var (factory, maxio) = CreateApp();

        var notOffered = await ClientFor(factory, NewUser()).PostAsync("api/subscriptions", SubscribeBody("retired-plan"));
        var missing = await ClientFor(factory, NewUser()).PostAsync("api/subscriptions", SubscribeBody(""));

        Assert.AreEqual(HttpStatusCode.BadRequest, notOffered.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.IsFalse(maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ConnectionDroppedAfterSubscriptionCreateIsSettledByReference()
    {
        var (factory, maxio) = CreateApp();
        maxio.DropNextSubscriptionCreate = true; // created at Maxio, but the response never arrives

        var response = await ClientFor(factory, NewUser()).PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json")); // never resent
        Assert.AreEqual(2, maxio.Count(HttpMethod.Get, "/subscriptions/lookup.json")); // pre-check + settlement re-read
    }

    [TestMethod]
    public async Task ConnectionFailureWithNoTraceIsPendingNotFailed()
    {
        var (factory, maxio) = CreateApp();
        maxio.DropNextSubscriptionCreate = false; // the create never landed
        var client = ClientFor(factory, NewUser());

        var response = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual("pending", (await ReadJson(response)).GetProperty("status").GetString());
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));

        // The claim is kept (not released): an immediate retry is not sent to Maxio again.
        var retry = await client.PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));

        var mine = await ReadJson(await client.GetAsync("api/my-subscriptions"));
        Assert.IsTrue(mine.GetProperty("hasPendingSubscription").GetBoolean());
    }

    [TestMethod]
    public async Task ConnectionDroppedAfterCustomerCreateIsSettledByReference()
    {
        var (factory, maxio) = CreateApp();
        maxio.DropNextCustomerCreateAfterCreating = true;

        var response = await ClientFor(factory, NewUser()).PostAsync("api/subscriptions", SubscribeBody("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public void HostRefusesToStartWithoutMaxioApiKey()
    {
        var (factory, _) = CreateApp(o => o.ApiKey = " ");

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
        Assert.IsFalse(ex.Message.Contains("placeholder"), "the message must not echo a configured value");
    }
}
