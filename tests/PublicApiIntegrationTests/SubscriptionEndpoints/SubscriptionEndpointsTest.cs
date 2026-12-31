using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    // Starting on https avoids the redirect from http, on which HttpClient would drop the bearer token.
    private static readonly WebApplicationFactoryClientOptions _clientOptions = new() { BaseAddress = new Uri("https://localhost") };

    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize() => _application = CreateApplication(FakeMaxio.API_KEY, FakeMaxio.FAMILY);

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "gold" });

        var response = await _application.CreateClient(_clientOptions).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "card-only", "silver", "gold" },
            response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var gold = response.SubscriptionPlans.Last();
        Assert.AreEqual(49.50m, gold.Price);
        Assert.AreEqual("EUR", gold.Currency);
        Assert.AreEqual("month", gold.IntervalUnit);
        Assert.IsTrue(response.SubscriptionPlans.First().RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribesAndReportsSubscriptionInAccount()
    {
        var client = CreateClient();

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsFalse(created!.AlreadySubscribed);
        Assert.AreEqual("gold plan", created.Subscription.PlanName);
        Assert.AreEqual(49.50m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 2, 27, 22, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);

        var others = await CreateClient(ApiTokenHelper.GetAdminUserToken())
            .GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneCustomerAndOneSubscription()
    {
        var client = CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => client.PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" })));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers[0]["email"]);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"unknown\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"retired\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"card-only\"}", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsInvalidRequests(string body, HttpStatusCode expected)
    {
        var content = new StringContent(body, MediaTypeHeaderValue.Parse("application/json"));

        var response = await CreateClient().PostAsync("api/subscriptions", content);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RetriesReadsThatFailTransiently()
    {
        _maxio.Failures.Enqueue(HttpStatusCode.ServiceUnavailable);

        var response = await CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsThrottlingAsUnavailableWithoutRetryingOrLeakingDetail()
    {
        _maxio.Failures.Enqueue(HttpStatusCode.TooManyRequests);

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);
        Assert.AreEqual(1, _maxio.Requests.Count);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new("internal detail"));
    }

    [TestMethod]
    [DataRow("wrong-key", FakeMaxio.FAMILY)]
    [DataRow(FakeMaxio.API_KEY, "wrong-family")]
    [DataRow("", FakeMaxio.FAMILY)]
    public async Task ReportsMisconfigurationAsUnavailable(string apiKey, string family)
    {
        using var application = CreateApplication(apiKey, family);
        var client = application.CreateClient(_clientOptions);
        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new("ApiKey"));
    }

    private HttpClient CreateClient(string? token = null)
    {
        var client = _application.CreateClient(_clientOptions);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private WebApplicationFactory<Program> CreateApplication(string apiKey, string family) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Maxio:ApiKey", apiKey)
            .UseSetting("Maxio:ProductFamilyHandle", family)
            .UseSetting("Maxio:BaseUrl", FakeMaxio.BASE_URL)
            .ConfigureTestServices(services => services
                .AddHttpClient(nameof(IBillingGateway))
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
}
