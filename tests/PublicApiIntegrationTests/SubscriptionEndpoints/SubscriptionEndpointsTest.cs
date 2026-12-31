using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string PLANS = "api/subscription-plans";
    private const string SUBSCRIBE = "api/subscriptions";
    private const string MINE = "api/my-subscriptions";

    private readonly FakeMaxio _maxio = new();
    private readonly List<WebApplicationFactory<Program>> _apps = new();

    [TestCleanup]
    public void Cleanup() => _apps.ForEach(a => a.Dispose());

    // All four settings are always supplied so that a developer's own user-secrets can never leak into a test.
    private HttpClient NewClient(string? token = null, string apiKey = "test-key", string subdomain = "", string baseUrl = "http://maxio.test/base")
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = apiKey,
                ["Maxio:Subdomain"] = subdomain,
                ["Maxio:ProductFamilyHandle"] = "family",
                ["Maxio:BaseUrl"] = baseUrl
            }));
            builder.ConfigureTestServices(services => services
                .AddHttpClient(MaxioServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
        _apps.Add(app);

        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync(SUBSCRIBE, new { planHandle });

    private static async Task<CreateSubscriptionResponse> Read(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;

    private static async Task<List<SubscriptionDto>> Mine(HttpClient client) =>
        (await client.GetFromJsonAsync<ListMySubscriptionsResponse>(MINE))!.Subscriptions;

    [TestMethod]
    public async Task AllEndpointsRequireAToken()
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(PLANS)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(MINE)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsSubscribablePlansFromEveryPageOfTheConfiguredFamily()
    {
        for (var i = 0; i < 200; i++)
        {
            _maxio.AddProduct($"bulk-{i}", $"Bulk {i}", 100_000 + i);
        }
        _maxio.AddProduct(null, "No handle", 1);
        _maxio.Products.Add(new FakeMaxio().Products[0]);
        _maxio.Products[^1]["handle"] = "retired";
        _maxio.Products[^1]["archived_at"] = "2020-01-01T00:00:00Z";

        var plans = (await NewClient().GetFromJsonAsync<ListSubscriptionPlansResponse>(PLANS))!.SubscriptionPlans;

        Assert.AreEqual(203, plans.Count);
        Assert.IsFalse(plans.Any(p => p.Handle is "retired" or ""));
        Assert.IsTrue(plans.Single(p => p.Handle == "card-only").RequiresPaymentMethod);
        var gold = plans.Single(p => p.Handle == "gold");
        Assert.AreEqual((299.00m, "EUR", 1, "month"), (gold.Price, gold.Currency, gold.Interval, gold.IntervalUnit));
    }

    [TestMethod]
    public async Task SubscribingCreatesCustomerAndSubscriptionAndIsReflectedInAccount()
    {
        var client = NewClient();
        Assert.AreEqual(0, (await Mine(client)).Count);

        var response = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await Read(response);
        Assert.IsFalse(body.AlreadySubscribed);
        Assert.AreEqual(("gold", "Gold", 299.00m, "EUR", "active"),
            (body.Subscription.PlanHandle, body.Subscription.PlanName, body.Subscription.Price, body.Subscription.Currency, body.Subscription.State));
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), body.Subscription.NextBillingAt);

        var customer = _maxio.Customers.Single();
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["reference"]);
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["email"]);
        Assert.AreEqual(body.Subscription.Id, (await Mine(client)).Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = NewClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe(client, "gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, (await Task.WhenAll(responses.Select(Read))).Select(r => r.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task LosingACreateRaceToAnotherServerAdoptsItsRecords()
    {
        // Another server completes the same signup between our lookups and our create calls.
        var other = NewClient();
        var raced = false;
        _maxio.Intercept = request =>
        {
            if (raced || request.Method != HttpMethod.Post)
            {
                return null;
            }
            raced = true;
            _maxio.Customers.Add(new() { ["id"] = 1, ["reference"] = "demouser@microsoft.com" });
            return null;
        };
        // Customer create conflicts and is adopted.
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(other, "gold")).StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);

        // Subscription create conflicts: hide the existing one from the list, as if it were not there yet.
        _maxio.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/1/subscriptions.json")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") }
            : null;
        var response = await Subscribe(other, "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await Read(response)).AlreadySubscribed);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CreateThatFailsAfterTakingEffectIsRecoveredNotRepeated()
    {
        _maxio.InterceptResponse = request => request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout) : null;

        var response = await Subscribe(NewClient(), "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task DifferentCasingOfTheUserNameIsTheSameCustomer()
    {
        var client = NewClient();
        await Subscribe(client, "gold");

        // Sign-in ignores case, and the token carries the name exactly as typed.
        var login = await client.PostAsJsonAsync("api/authenticate", new { username = "DemoUser@Microsoft.com", password = "Pass@word1" });
        var token = (await login.Content.ReadFromJsonAsync<Dictionary<string, object>>())!["token"].ToString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ShoppersOnlySeeTheirOwnSubscriptions()
    {
        var client = NewClient();
        await Subscribe(client, "gold");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());

        Assert.AreEqual(0, (await Mine(client)).Count);
    }

    [TestMethod]
    public async Task CanResubscribeAfterCancellationMoreThanOnceButNeverHoldsTwo()
    {
        var client = NewClient();
        for (var i = 1; i <= 3; i++)
        {
            Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "gold")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client, "gold")).StatusCode);
            Assert.AreEqual(i, _maxio.Subscriptions.Count);
            _maxio.Subscriptions[^1]["state"] = "canceled";
        }

        var mine = await Mine(client);
        Assert.IsTrue(mine.All(s => !s.IsCurrent && s.NextBillingAt is null));
    }

    [TestMethod]
    public async Task CanTakeAPlanAgainAfterBeingMovedOffItInMaxio()
    {
        var client = NewClient();
        await Subscribe(client, "gold");
        _maxio.Subscriptions[0]["product"] = _maxio.Products[1].DeepClone();

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client, "silver")).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionDueToCancelHasNoNextBillingDate()
    {
        var client = NewClient();
        await Subscribe(client, "gold");
        _maxio.Subscriptions[0]["cancel_at_end_of_period"] = true;

        var mine = (await Mine(client)).Single();
        Assert.IsTrue(mine.IsCurrent && mine.CancelAtEndOfPeriod);
        Assert.IsNull(mine.NextBillingAt);
        Assert.IsNotNull(mine.CurrentPeriodEndsAt);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"card-only\"}", HttpStatusCode.UnprocessableEntity)]
    public async Task InvalidRequestsAreRefusedWithoutCreatingAnything(string json, HttpStatusCode expected)
    {
        var response = await NewClient().PostAsync(SUBSCRIBE, new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse(_maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task RejectedSignupReportsWhyAndCanBeRetried()
    {
        var client = NewClient();
        _maxio.Intercept = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? FakeMaxio.Errors("Some reason.") : null;
        var rejected = await Subscribe(client, "gold");
        _maxio.Intercept = _ => null;

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "Some reason.");
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "gold")).StatusCode);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, 1)]
    [DataRow(HttpStatusCode.TooManyRequests, 1)]
    [DataRow(HttpStatusCode.UnprocessableEntity, 1)]
    [DataRow(HttpStatusCode.InternalServerError, 3)]
    public async Task ProviderFailuresBecome503WithoutLeakingDetail(HttpStatusCode status, int expectedAttempts)
    {
        _maxio.Intercept = _ => new HttpResponseMessage(status) { Content = new StringContent("{\"errors\":[\"internal detail\"]}") };

        var response = await NewClient().GetAsync(MINE);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
        Assert.AreEqual(expectedAttempts, _maxio.Requests.Count);
    }

    [TestMethod]
    [DataRow("", "", "http://maxio.test")]
    [DataRow("key", "", "")]
    [DataRow("key", "evil.example/", "")]
    [DataRow("key", "site", "not a url")]
    public async Task MissingOrInvalidSettingsDisableOnlyBilling(string apiKey, string subdomain, string baseUrl)
    {
        var client = NewClient(apiKey: apiKey, subdomain: subdomain, baseUrl: baseUrl);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(PLANS)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    [DataRow("acme", "", "https://acme.chargify.com/site.json")]
    [DataRow("ignored", "https://proxy.test:8443/a/b", "https://proxy.test:8443/a/b/site.json")]
    [DataRow("", "https://proxy.test/a/", "https://proxy.test/a/site.json")]
    public async Task BaseAddressComesFromOverrideElseSubdomain(string subdomain, string baseUrl, string expected)
    {
        await NewClient(subdomain: subdomain, baseUrl: baseUrl).GetAsync(PLANS);

        var request = _maxio.Requests.First();
        Assert.AreEqual(expected, request.RequestUri!.AbsoluteUri);
        Assert.AreEqual("test-key:x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
    }
}
