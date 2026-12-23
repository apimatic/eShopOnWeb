using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string DemoUser = "demouser@microsoft.com";
    private const string AdminUser = "admin@microsoft.com";

    private SubscriptionApiFactory _factory = null!;
    private FakeMaxioServer Maxio => _factory.Maxio;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new SubscriptionApiFactory();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var model = (await response.Content.ReadAsStringAsync()).FromJson<T>();
        Assert.IsNotNull(model);
        return model;
    }

    private static async Task<string> ReadErrorMessageAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual((int)response.StatusCode, document.RootElement.GetProperty("StatusCode").GetInt32());
        return document.RootElement.GetProperty("Message").GetString()!;
    }

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task EveryEndpointRequiresABearerToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = Json(new { planHandle = "eshop-pro" });
        }

        var response = await _factory.CreateHttpsClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RejectsATokenThatWasNotIssuedByThisApi()
    {
        var client = _factory.CreateHttpsClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer not-a-real-token");

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredProductFamily()
    {
        var response = await _factory.CreateClientFor(DemoUser).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEqual(new[] { "card-only", "basic-plan", "eshop-pro" }, model.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var pro = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);

        var request = Maxio.Requests.Single();
        Assert.AreEqual($"/sandbox/product_families/handle:{FakeMaxioServer.ProductFamilyHandle}/products.json", request.Path);
    }

    [TestMethod]
    public async Task SubscribingCreatesTheMaxioCustomerAndSubscriptionAndConfirmsThem()
    {
        var response = await _factory.CreateClientFor(DemoUser).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.IsTrue(model.Created);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsTrue(model.Subscription.IsLive);
        Assert.IsNotNull(model.Subscription.NextBillingAt);
        Assert.IsTrue(model.Subscription.NextBillingAt > DateTimeOffset.UtcNow.AddDays(27));

        var customer = Maxio.Customers.Single();
        Assert.AreEqual(DemoUser, (string?)customer["reference"]);
        Assert.AreEqual(DemoUser, (string?)customer["email"]);
        Assert.AreEqual("demouser", (string?)customer["first_name"]);

        var subscription = Maxio.Subscriptions.Single();
        Assert.AreEqual(model.Subscription.Id, subscription["id"]!.ToString());

        using var sent = Maxio.RequestsTo("POST", "/subscriptions.json").Single().BodyJson();
        var sentSubscription = sent.RootElement.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", sentSubscription.GetProperty("product_handle").GetString());
        Assert.AreEqual(DemoUser, sentSubscription.GetProperty("customer_reference").GetString());
        Assert.AreEqual("remittance", sentSubscription.GetProperty("payment_collection_method").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(sent.RootElement.GetProperty("uniqueness_token").GetString()));
    }

    [TestMethod]
    public async Task TalksToTheConfiguredBaseUrlWithTheConfiguredApiKey()
    {
        await _factory.CreateClientFor(DemoUser).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        var expectedAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{FakeMaxioServer.ApiKey}:x"));
        Assert.IsTrue(Maxio.Requests.Count >= 4);
        Assert.IsTrue(Maxio.Requests.All(r => r.Authorization == expectedAuthorization));
        Assert.IsTrue(Maxio.Requests.All(r => r.Path.StartsWith("/sandbox/", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task UsesTheNamesFromTheRequestForANewCustomer()
    {
        await _factory.CreateClientFor(DemoUser).PostAsync("api/subscriptions",
            Json(new { planHandle = "eshop-pro", firstName = "Ada", lastName = "Lovelace" }));

        var customer = Maxio.Customers.Single();
        Assert.AreEqual("Ada", (string?)customer["first_name"]);
        Assert.AreEqual("Lovelace", (string?)customer["last_name"]);
    }

    [TestMethod]
    public async Task SubscribingAgainReturnsTheSameSubscription()
    {
        var client = _factory.CreateClientFor(DemoUser);
        var first = await ReadAsync<CreateSubscriptionResponse>(
            await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" })));

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var second = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ADoubleClickNeverCreatesTwoCustomersOrTwoSubscriptions()
    {
        Maxio.Latency = TimeSpan.FromMilliseconds(25);
        var client = _factory.CreateClientFor(DemoUser);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var models = await Task.WhenAll(responses.Select(ReadAsync<CreateSubscriptionResponse>));
        Assert.AreEqual(1, models.Select(m => m.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
        Assert.AreEqual(1, Maxio.RequestsTo("POST", "/customers.json").Count);
        Assert.AreEqual(1, Maxio.RequestsTo("POST", "/subscriptions.json").Count);
    }

    [TestMethod]
    public async Task TheSameUserIsTheSameCustomerHoweverTheNameIsCasedInTheToken()
    {
        await _factory.CreateClientFor(DemoUser).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        var response = await _factory.CreateClientFor("DemoUser@Microsoft.COM")
            .PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(1, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ASubscriptionCanBeTakenOutAgainAfterItWasCanceled()
    {
        var client = _factory.CreateClientFor(DemoUser);
        var first = await ReadAsync<CreateSubscriptionResponse>(
            await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" })));
        Maxio.CancelAllSubscriptions();

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var second = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreNotEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, Maxio.Customers.Count);
        Assert.AreEqual(2, Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyAndCreatesNothingBeforeSubscribing()
    {
        var response = await _factory.CreateClientFor(DemoUser).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadAsync<ListMySubscriptionsResponse>(response)).Subscriptions.Count);
        Assert.AreEqual(0, Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsReflectsWhatTheCallerSubscribedTo()
    {
        var client = _factory.CreateClientFor(DemoUser);
        var created = await ReadAsync<CreateSubscriptionResponse>(
            await client.PostAsync("api/subscriptions", Json(new { planHandle = "basic-plan" })));

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var subscription = (await ReadAsync<ListMySubscriptionsResponse>(response)).Subscriptions.Single();
        Assert.AreEqual(created.Subscription.Id, subscription.Id);
        Assert.AreEqual("basic-plan", subscription.PlanHandle);
        Assert.AreEqual("Basic Plan", subscription.PlanName);
        Assert.AreEqual(29.00m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingAt);
    }

    [TestMethod]
    public async Task UsersOnlySeeTheirOwnSubscriptions()
    {
        await _factory.CreateClientFor(DemoUser).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));
        await _factory.CreateClientFor(AdminUser).PostAsync("api/subscriptions", Json(new { planHandle = "basic-plan" }));

        var demo = await ReadAsync<ListMySubscriptionsResponse>(await _factory.CreateClientFor(DemoUser).GetAsync("api/my-subscriptions"));
        var admin = await ReadAsync<ListMySubscriptionsResponse>(await _factory.CreateClientFor(AdminUser).GetAsync("api/my-subscriptions"));

        Assert.AreEqual("eshop-pro", demo.Subscriptions.Single().PlanHandle);
        Assert.AreEqual("basic-plan", admin.Subscriptions.Single().PlanHandle);
        Assert.AreEqual(2, Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ATokenForAUserThatDoesNotExistIsUnauthorized()
    {
        var client = _factory.CreateClientFor("ghost@example.com");

        var list = await client.GetAsync("api/my-subscriptions");
        var subscribe = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscribe.StatusCode);
        Assert.AreEqual(0, Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task UnknownPlanIsNotFound()
    {
        var response = await _factory.CreateClientFor(DemoUser).PostAsync("api/subscriptions", Json(new { planHandle = "no-such-plan" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await ReadErrorMessageAsync(response), "no-such-plan");
        Assert.AreEqual(0, Maxio.Customers.Count);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"planHandle\":\"   \"}")]
    [DataRow("{not json")]
    [DataRow("")]
    public async Task MissingOrUnreadablePlanHandleIsABadRequest(string body)
    {
        var response = await _factory.CreateClientFor(DemoUser)
            .PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace(await ReadErrorMessageAsync(response)));
        Assert.AreEqual(0, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ARefusalByMaxioIsRelayedAndCanBeRetried()
    {
        var client = _factory.CreateClientFor(DemoUser);

        var first = await client.PostAsync("api/subscriptions", Json(new { planHandle = "card-only" }));
        var second = await client.PostAsync("api/subscriptions", Json(new { planHandle = "card-only" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, first.StatusCode);
        StringAssert.Contains(await ReadErrorMessageAsync(first), "Payment profile: cannot be blank.");
        // The retry is evaluated again by Maxio rather than bouncing off duplicate prevention.
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.AreEqual(0, Maxio.Subscriptions.Count);
        Assert.AreEqual(1, Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task MaxioOutageIsReportedAsServiceUnavailable()
    {
        Maxio.FailWith = HttpStatusCode.InternalServerError;

        var response = await _factory.CreateClientFor(DemoUser).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace(await ReadErrorMessageAsync(response)));
    }

    [TestMethod]
    public async Task MaxioThrottlingIsReportedWithRetryAfter()
    {
        Maxio.FailWith = HttpStatusCode.TooManyRequests;
        Maxio.RetryAfterSeconds = 90;

        var response = await _factory.CreateClientFor(DemoUser).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(TimeSpan.FromSeconds(90), response.Headers.RetryAfter?.Delta);
        Assert.AreEqual(1, Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RefusedCredentialsAreABadGatewayAndNeverLeakTheKey()
    {
        _factory.Settings["Maxio:ApiKey"] = "a-wrong-api-key";

        var response = await _factory.CreateClientFor(DemoUser).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("a-wrong-api-key"));
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    [DataRow("Maxio:BaseUrl")]
    public async Task WithoutMaxioSettingsTheEndpointsAnswerServiceUnavailableAndTheRestOfTheApiWorks(string missingSetting)
    {
        _factory.Settings[missingSetting] = "";
        var client = _factory.CreateClientFor(DemoUser);

        var plans = await client.GetAsync("api/subscription-plans");
        var subscribe = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));
        var catalog = await client.GetAsync("api/catalog-brands");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, subscribe.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, catalog.StatusCode);
        Assert.AreEqual(0, Maxio.Requests.Count);
    }
}
