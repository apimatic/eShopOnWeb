using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string BaseUrl = "https://maxio.test/api-root";

    private readonly FakeMaxio _maxio = new FakeMaxio()
        .AddProduct("gold", 4999)
        .AddProduct("silver", 1050)
        .AddProduct("card-only", 700, requireCreditCard: true);
    private readonly List<IDisposable> _disposables = new();

    [TestCleanup]
    public void Cleanup() => _disposables.ForEach(d => d.Dispose());

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = CreateHost().CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client, "gold")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamilyUsingTheBaseUrlVerbatim()
    {
        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "card-only", "silver", "gold" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var gold = response.SubscriptionPlans.Last();
        Assert.AreEqual("Name of gold", gold.Name);
        Assert.AreEqual(49.99m, gold.Price);
        Assert.AreEqual("EUR", gold.Currency);
        Assert.AreEqual(1, gold.Interval);
        Assert.AreEqual("month", gold.IntervalUnit);
        Assert.IsFalse(gold.RequiresPaymentMethod);
        Assert.IsTrue(response.SubscriptionPlans.First().RequiresPaymentMethod);

        Assert.IsTrue(_maxio.Requests.All(r => r.RequestUri!.AbsoluteUri.StartsWith(BaseUrl + "/")));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x"));
        Assert.IsTrue(_maxio.Requests.All(r => r.Headers.Authorization!.ToString() == $"Basic {credentials}"));
    }

    [TestMethod]
    public async Task DerivesTheBaseAddressFromTheSubdomainWhenNoBaseUrlIsSet()
    {
        var client = CreateClient(new() { ["Maxio:BaseUrl"] = "", ["Maxio:Subdomain"] = "some-site" });

        (await client.GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();

        Assert.IsTrue(_maxio.Requests.All(r => r.RequestUri!.GetLeftPart(UriPartial.Authority) == "https://some-site.chargify.com"));
    }

    [TestMethod]
    public async Task ReadsEveryPageOfTheCatalog()
    {
        for (var i = 0; i < 200; i++)
        {
            _maxio.AddProduct($"extra-{i}", 100);
        }

        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(203, response!.SubscriptionPlans.Count);
    }

    [TestMethod]
    public async Task SubscribesAndReflectsTheSubscriptionInTheCallersAccountOnly()
    {
        var host = CreateHost();
        var client = CreateClient(host);
        Assert.AreEqual(0, (await MySubscriptionsAsync(client)).Count);

        var response = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var confirmation = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
        Assert.AreEqual("gold", confirmation.PlanHandle);
        Assert.AreEqual("Name of gold", confirmation.PlanName);
        Assert.AreEqual(49.99m, confirmation.Price);
        Assert.AreEqual("EUR", confirmation.Currency);
        Assert.AreEqual("active", confirmation.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T16:04:44+05:00"), confirmation.NextBillingDate);

        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
        Assert.AreEqual(confirmation.Id, (await MySubscriptionsAsync(client)).Single().Id);
        Assert.AreEqual(0, (await MySubscriptionsAsync(CreateClient(host, ApiTokenHelper.GetAdminUserToken()))).Count);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneCustomerAndOneSubscription()
    {
        var client = CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync(client, "gold")));

        await AssertSingleSubscriptionAsync(responses);
        Assert.AreEqual(1, _maxio.Signups.Count);
    }

    [TestMethod]
    public async Task RacingAppInstancesCreateOneCustomerAndOneSubscription()
    {
        // The barrier makes both instances find no subscription before either one signs up.
        _maxio.SignupBarrier = new Barrier(2);
        var clients = new[] { CreateClient(), CreateClient() };

        var responses = await Task.WhenAll(clients.Select(c => SubscribeAsync(c, "gold")));

        await AssertSingleSubscriptionAsync(responses);
        Assert.AreEqual(2, _maxio.Signups.Count);
    }

    [TestMethod]
    public async Task RetriesWithoutDuplicatingWhenTheSignupResponseIsLost()
    {
        _maxio.LoseNextSignupResponse = true;

        var response = await SubscribeAsync(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(2, _maxio.Signups.Count);
    }

    [TestMethod]
    public async Task AllowsDifferentPlansAndSubscribingAgainAfterCancellation()
    {
        var client = CreateClient();
        await SubscribeAsync(client, "gold");
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(client, "silver")).StatusCode);
        _maxio.Subscriptions[0]["state"] = "canceled";

        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(client, "gold")).StatusCode);

        var gold = (await MySubscriptionsAsync(client)).Where(s => s.PlanHandle == "gold").ToList();
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, gold.Select(s => s.State).ToArray());
        Assert.IsNotNull(gold[0].NextBillingDate);
        Assert.IsNull(gold[1].NextBillingDate);
        Assert.AreEqual(1, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task WaitsForASignupInProgressElsewhereToSettle()
    {
        var client = CreateClient();
        await SubscribeAsync(client, "gold");
        _maxio.Subscriptions[0]["state"] = "pending";
        _maxio.PendingReads = 2;

        var response = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("active", (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription.State);
        Assert.AreEqual(1, _maxio.Signups.Count);
    }

    [DataTestMethod]
    [DataRow("past_due")]
    [DataRow("on_hold")]
    [DataRow("a_state_added_later")]
    public async Task DoesNotSignUpAgainWhileASubscriptionIsInTrouble(string state)
    {
        var client = CreateClient();
        await SubscribeAsync(client, "gold");
        _maxio.Subscriptions[0]["state"] = state;

        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync(client, "gold")).StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RejectsInvalidRequestsWithoutWritingToMaxio()
    {
        var client = CreateClient();

        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(client, "unknown")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(client, " ")).StatusCode);
        var malformed = new StringContent("{", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", malformed)).StatusCode);
        Assert.IsTrue(_maxio.Requests.All(r => r.Method == HttpMethod.Get));
    }

    [TestMethod]
    public async Task ReportsWhyMaxioRejectedAPlanThatNeedsACard()
    {
        var response = await SubscribeAsync(CreateClient(), "card-only");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Payment profile: cannot be blank.");
        Assert.IsFalse(_maxio.Signups.Single().ContainsKey("payment_collection_method"));
    }

    [TestMethod]
    public async Task ReportsBillingAsUnavailableWhenMaxioFails()
    {
        _maxio.IsDown = true;

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(3, _maxio.Requests.Count, "transient failures are retried");
    }

    [TestMethod]
    public async Task OnlyBillingIsAffectedByMissingSettings()
    {
        var client = CreateClient(new() { ["Maxio:ApiKey"] = "" });

        var response = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("ApiKey"));
        Assert.AreEqual(0, _maxio.Requests.Count);

        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }

    private async Task AssertSingleSubscriptionAsync(HttpResponseMessage[] responses)
    {
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(responses.Length - 1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<CreateSubscriptionResponse>()));
        Assert.AreEqual(1, bodies.Select(b => b!.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle)
        => client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<List<SubscriptionDto>> MySubscriptionsAsync(HttpClient client)
        => (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;

    private HttpClient CreateClient(Dictionary<string, string?>? settings = null) => CreateClient(CreateHost(settings));

    private static HttpClient CreateClient(WebApplicationFactory<Program> host, string? token = null)
    {
        // https, because the HTTPS redirect (active when an https port is configured) drops the token.
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private WebApplicationFactory<Program> CreateHost(Dictionary<string, string?>? overrides = null)
    {
        // Every key is set, so that a developer's own user secrets never reach these tests.
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "unused",
            ["Maxio:ProductFamilyHandle"] = _maxio.ProductFamilyHandle,
            ["Maxio:BaseUrl"] = BaseUrl
        };
        foreach (var (key, value) in overrides ?? new())
        {
            settings[key] = value;
        }

        var root = new WebApplicationFactory<Program>();
        var host = root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureServices(services => services
                .AddHttpClient(MaxioServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan));
        });
        _disposables.Add(root);
        return host;
    }
}
