using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private MaxioOptions _options = new() { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "test-family" };
    private WebApplicationFactory<Program>? _application;

    [TestInitialize]
    public void Initialize()
    {
        _maxio.AddPlan("gold", 1999);
        _maxio.AddPlan("silver", 500);
    }

    [TestCleanup]
    public void Cleanup() => _application?.Dispose();

    private HttpClient NewClient(string? token)
    {
        _application ??= new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Replaces whatever the developer has in user-secrets, so tests can never reach a real site.
            services.Configure<MaxioOptions>(options =>
            {
                options.ApiKey = _options.ApiKey;
                options.Subdomain = _options.Subdomain;
                options.ProductFamilyHandle = _options.ProductFamilyHandle;
                options.BaseUrl = _options.BaseUrl;
            });
            services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));

        // https, as the redirect from http would drop the authorization header
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private HttpClient NewShopperClient() => NewClient(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new CreateSubscriptionRequest { PlanHandle = planHandle });

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { planHandle = "gold" }) };

        var response = await NewClient(token: null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        _maxio.AddPlan(null, 1);

        var model = await NewShopperClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "gold", "silver" }, model!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var gold = model.SubscriptionPlans[0];
        Assert.AreEqual(19.99m, gold.Price);
        Assert.AreEqual("EUR", gold.Currency);
        Assert.AreEqual(1, gold.Interval);
        Assert.AreEqual("month", gold.IntervalUnit);

        var sent = _maxio.Requests[0];
        Assert.AreEqual("https://test-site.chargify.com", sent.RequestUri!.GetLeftPart(UriPartial.Authority));
        Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), sent.Headers.Authorization!.Parameter);
    }

    [TestMethod]
    public async Task ListsPlansBeyondTheFirstPage()
    {
        for (var i = 0; i < 200; i++)
        {
            _maxio.AddPlan($"plan-{i}", 100);
        }

        var model = await NewShopperClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(202, model!.SubscriptionPlans.Count);
    }

    [TestMethod]
    [DataRow("https://billing.example/maxio")]
    [DataRow("https://billing.example/maxio/")]
    public async Task UsesBaseUrlInsteadOfSubdomain(string baseUrl)
    {
        _options.BaseUrl = baseUrl;
        _options.Subdomain = null;

        await NewShopperClient().GetAsync("api/subscription-plans");

        StringAssert.StartsWith(_maxio.Requests[0].RequestUri!.ToString(), "https://billing.example/maxio/product_families/");
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var client = NewShopperClient();
        var before = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);

        var response = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
        Assert.AreEqual("gold", created.PlanHandle);
        Assert.AreEqual(19.99m, created.Price);
        Assert.AreEqual("EUR", created.Currency);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T10:00:00+05:00"), created.NextBillingDate);

        var after = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Id, after!.Subscriptions.Single().Id);

        var customer = _maxio.Customers.Single();
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["reference"]);
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["email"]);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        var client = NewShopperClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SubscribeAsync(client, "gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        foreach (var response in responses)
        {
            var model = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
            Assert.AreEqual("active", model!.Subscription.State);
        }
    }

    [TestMethod]
    public async Task DoesNotShowOtherShoppersSubscriptions()
    {
        await SubscribeAsync(NewShopperClient(), "gold");

        var model = await NewClient(ApiTokenHelper.GetAdminUserToken()).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, model!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("nope", HttpStatusCode.NotFound)]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RefusesInvalidPlan(string? planHandle, HttpStatusCode expected)
    {
        var response = await SubscribeAsync(NewShopperClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReturnsBadRequestGivenMalformedJson()
    {
        var response = await NewShopperClient().PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task PassesOnTheReasonForARejection()
    {
        _maxio.Intercept = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"errors\":[\"Card needed\"]}") }
            : null;

        var response = await SubscribeAsync(NewShopperClient(), "gold");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Card needed");
    }

    [TestMethod]
    public async Task RetriesReadsThroughABriefOutage()
    {
        var failures = 0;
        _maxio.Intercept = _ => failures++ switch
        {
            0 => new HttpResponseMessage(HttpStatusCode.BadGateway),
            1 => throw new HttpRequestException("connection reset"),
            _ => null
        };

        var response = await NewShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.TooManyRequests)]
    [DataRow(HttpStatusCode.InternalServerError)]
    public async Task HidesBillingFailuresFromShoppers(HttpStatusCode status)
    {
        _maxio.Intercept = _ => new HttpResponseMessage(status) { Content = new StringContent("{\"errors\":[\"internal detail\"]}") };

        var response = await NewShopperClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
    }

    [TestMethod]
    public async Task ReportsUnavailableWhenNotConfigured()
    {
        _options = new MaxioOptions();

        var response = await NewShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }
}
