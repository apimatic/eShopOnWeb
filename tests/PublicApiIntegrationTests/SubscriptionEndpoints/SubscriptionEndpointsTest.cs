using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string PlansPath = "api/subscription-plans";
    private const string SubscribePath = "api/subscriptions";
    private const string MinePath = "api/my-subscriptions";

    private readonly ApiFactory _factory = new();
    // The in-memory database is shared by every test in the process, so each test uses its own shopper.
    private readonly string _user = $"{Guid.NewGuid():N}@example.com";

    private FakeMaxio Maxio => _factory.Maxio;

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    [TestMethod]
    public async Task EveryEndpointRequiresAToken()
    {
        var client = _factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(PlansPath)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(MinePath)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync(SubscribePath, Json("""{"planHandle":"pro"}"""))).StatusCode);
        Assert.IsTrue(Maxio.Calls.IsEmpty);
    }

    [TestMethod]
    public async Task ListsThePlansOnOfferInTheConfiguredFamily()
    {
        var response = await ReadAsync<ListSubscriptionPlansResponse>(await ClientFor(_user).GetAsync(PlansPath));

        CollectionAssert.AreEqual(new[] { "pro", "basic", "card-only" }, response.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.IsFalse(response.IsTruncated);
        var pro = response.SubscriptionPlans[0];
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("EUR", pro.Currency);
        Assert.AreEqual("month", pro.IntervalUnit);

        var call = Maxio.Calls.First();
        Assert.AreEqual("https://test-site.chargify.com/product_families/handle%3Atest-family/products.json", call.Uri.GetLeftPart(UriPartial.Path));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x")), call.Authorization);
    }

    [TestMethod]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        Maxio.Products.Clear();
        Maxio.Products.AddRange(Enumerable.Range(1, 2001).Select(i => FakeMaxio.Product(i, $"plan-{i}", "Plan", 100)));

        var response = await ReadAsync<ListSubscriptionPlansResponse>(await ClientFor(_user).GetAsync(PlansPath));

        Assert.IsTrue(response.IsTruncated);
        Assert.AreEqual(2000, response.SubscriptionPlans.Count);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync("plan-2001")).StatusCode);
    }

    [TestMethod]
    public async Task SubscribingConfirmsThePlanAndShowsUpInTheAccount()
    {
        Assert.AreEqual(0, (await MineAsync()).Count);

        var httpResponse = await SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, httpResponse.StatusCode);
        var response = await ReadAsync<CreateSubscriptionResponse>(httpResponse);
        Assert.AreEqual("created", response.Status);
        var subscription = response.Subscription!;
        Assert.AreEqual("Pro", subscription.PlanName);
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingDate);

        var sent = JsonNode.Parse(Maxio.Calls.Single(c => c.Method == HttpMethod.Post && c.Uri.AbsolutePath == "/subscriptions.json").Body!)!["subscription"]!;
        Assert.AreEqual("pro", (string?)sent["product_handle"]);
        Assert.AreEqual("remittance", (string?)sent["payment_collection_method"]);

        Assert.AreEqual(subscription.Id, (await MineAsync()).Single().Id);
        Assert.AreEqual(0, (await MineAsync($"other-{_user}")).Count);
    }

    [TestMethod]
    public async Task SimultaneousClicksCreateOneCustomerAndOneSubscription()
    {
        // The token repeats the casing typed at login, so the same shopper can arrive under two spellings.
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => SubscribeAsync("pro", i % 2 == 0 ? _user : _user.ToUpperInvariant())));

        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var bodies = await Task.WhenAll(responses.Select(ReadAsync<CreateSubscriptionResponse>));
        Assert.AreEqual(1, bodies.Select(b => b.Subscription!.Id).Distinct().Count());
        Assert.IsTrue(bodies.All(b => b.Subscription!.NextBillingDate is not null));
    }

    [TestMethod]
    public async Task ARepeatedSubscribeReturnsTheExistingSubscription()
    {
        var first = await ReadAsync<CreateSubscriptionResponse>(await SubscribeAsync("pro"));

        var again = await SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var response = await ReadAsync<CreateSubscriptionResponse>(again);
        Assert.AreEqual("existing", response.Status);
        Assert.AreEqual(first.Subscription!.Id, response.Subscription!.Id);
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    [DataRow("on_hold", HttpStatusCode.OK)]
    [DataRow("a_state_added_later", HttpStatusCode.OK)]
    [DataRow("canceled", HttpStatusCode.Created)]
    [DataRow("expired", HttpStatusCode.Created)]
    public async Task OnlyAnEndedSubscriptionCanBeBoughtAgain(string state, HttpStatusCode expected)
    {
        var first = await ReadAsync<CreateSubscriptionResponse>(await SubscribeAsync("pro"));
        Maxio.SetState(first.Subscription!.Id, state);

        Assert.AreEqual(expected, (await SubscribeAsync("pro")).StatusCode);

        var ended = (await MineAsync()).Single(s => s.Id == first.Subscription.Id);
        Assert.AreEqual(state, ended.State);
        Assert.AreEqual(expected == HttpStatusCode.Created, ended.NextBillingDate is null);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"unknown"}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"retired"}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{not json""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"card-only"}""", HttpStatusCode.UnprocessableEntity)]
    public async Task ARequestThatCannotBeAcceptedWritesNothing(string body, HttpStatusCode expected)
    {
        var response = await ClientFor(_user).PostAsync(SubscribePath, Json(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse(Maxio.Calls.Any(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    [DataRow("/customers.json")]
    [DataRow("/subscriptions.json")]
    public async Task AWriteWhoseAnswerIsLostIsLookedUpInsteadOfRepeated(string path)
    {
        Maxio.After = request => IsPostTo(request, path) ? throw new HttpRequestException("connection reset") : null;

        var response = await SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, path));
        Assert.AreEqual(1, (await MineAsync()).Count);
    }

    [TestMethod]
    [DataRow("/customers.json", true)]
    [DataRow("/subscriptions.json", true)]
    [DataRow("/subscriptions.json", false)]
    public async Task AWriteWithAnUnknownOutcomeIsPendingAndNotSentAgain(string path, bool dropConnection)
    {
        Maxio.Before = request => !IsPostTo(request, path) ? null
            : dropConnection ? throw new HttpRequestException("connection reset")
            : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("oops") };

        for (var i = 0; i < 2; i++)
        {
            var response = await SubscribeAsync("pro");
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
            var body = await ReadAsync<CreateSubscriptionResponse>(response);
            Assert.AreEqual("pending", body.Status);
            Assert.IsNull(body.Subscription);
        }

        Assert.AreEqual(1, Maxio.Count(HttpMethod.Post, path));
    }

    [TestMethod]
    public async Task ARefusalIsReportedAndDoesNotBlockALaterAttempt()
    {
        Maxio.Before = request => IsPostTo(request, "/subscriptions.json")
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Product: is not available.") })
            : null;

        var refused = await SubscribeAsync("pro");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Product: is not available.");

        Maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.OK, HttpStatusCode.BadGateway)]
    public async Task AProviderFailureIsNotBlamedOnTheCallerOrLeaked(HttpStatusCode maxioStatus, HttpStatusCode expected)
    {
        Maxio.Before = _ => new HttpResponseMessage(maxioStatus) { Content = new StringContent("<html>internal detail</html>") };

        var response = await ClientFor(_user).GetAsync(PlansPath);

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("internal detail") || body.Contains("chargify") || body.Contains("Maxio"), body);
    }

    [TestMethod]
    public async Task AnUnreachableProviderIsReportedAsUnavailable()
    {
        Maxio.Before = _ => throw new HttpRequestException("no route");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await ClientFor(_user).GetAsync(MinePath)).StatusCode);
    }

    [TestMethod]
    public async Task AFailedCustomerLookupNeverCreatesACustomer()
    {
        Maxio.Before = request => request.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json")
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("") }
            : null;

        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(0, Maxio.Count(HttpMethod.Post, "/customers.json"));
    }

    [TestMethod]
    public async Task PlansAreListedWithoutACurrencyWhenTheSiteCannotBeRead()
    {
        Maxio.Before = request => request.RequestUri!.AbsolutePath.EndsWith("/site.json")
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") }
            : null;

        var response = await ReadAsync<ListSubscriptionPlansResponse>(await ClientFor(_user).GetAsync(PlansPath));

        Assert.AreEqual(3, response.SubscriptionPlans.Count);
        Assert.IsNull(response.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    public async Task ABaseUrlReplacesTheAddressDerivedFromTheSubdomain()
    {
        using var factory = new ApiFactory(new() { ["Maxio:BaseUrl"] = "http://localhost:9999/maxio", ["Maxio:Subdomain"] = "" });

        (await ClientFor(_user, factory).GetAsync(PlansPath)).EnsureSuccessStatusCode();

        Assert.IsTrue(factory.Maxio.Calls.All(c => c.Uri.AbsoluteUri.StartsWith("http://localhost:9999/maxio/")));
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey", " ")]
    [DataRow("Maxio:ProductFamilyHandle", "")]
    [DataRow("Maxio:Subdomain", "")]
    [DataRow("Maxio:Subdomain", "https://site.chargify.com")]
    [DataRow("Maxio:BaseUrl", "not-a-url")]
    public void TheHostRefusesToStartWithoutUsableSettings(string key, string value)
    {
        using var factory = new ApiFactory(new() { [key] = value });

        var exception = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());

        StringAssert.Contains(exception.Message, key);
    }

    private static bool IsPostTo(HttpRequestMessage request, string path) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == path;

    private HttpClient ClientFor(string user, ApiFactory? factory = null)
    {
        var client = (factory ?? _factory).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(user));
        return client;
    }

    private Task<HttpResponseMessage> SubscribeAsync(string planHandle, string? user = null) =>
        ClientFor(user ?? _user).PostAsync(SubscribePath, Json($$"""{"planHandle":"{{planHandle}}"}"""));

    private async Task<List<SubscriptionDto>> MineAsync(string? user = null) =>
        (await ReadAsync<ListMySubscriptionsResponse>(await ClientFor(user ?? _user).GetAsync(MinePath))).Subscriptions;

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync()).FromJson<T>()!;
    }
}
