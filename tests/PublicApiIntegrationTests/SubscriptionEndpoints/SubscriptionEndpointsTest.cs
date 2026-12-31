using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
    private readonly FakeMaxio _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = null
    };
    private WebApplicationFactory<Program>? _application;

    [TestInitialize]
    public void Initialize()
    {
        _maxio.AddProduct("pro", 29900);
        _maxio.AddProduct("basic", 2900);
    }

    [TestCleanup]
    public void Cleanup() => _application?.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "basic" });
        }

        var response = await CreateClient(authenticated: false).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsOfferedPlans()
    {
        _maxio.AddProduct("retired", 100, archivedAt: "2026-01-01T00:00:00Z");
        _maxio.AddProduct(null, 100);

        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "basic", "pro" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var plan = response.SubscriptionPlans[0];
        Assert.AreEqual(29.00m, plan.Price);
        Assert.AreEqual("USD", plan.Currency);
        Assert.AreEqual(1, plan.Interval);
        Assert.AreEqual("month", plan.IntervalUnit);

        var request = _maxio.Requests.First();
        Assert.AreEqual("https://test-site.chargify.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
        Assert.AreEqual("test-key:x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
    }

    [TestMethod]
    public async Task ListsPlansAcrossPages()
    {
        for (var i = 0; i < 250; i++)
        {
            _maxio.AddProduct($"extra-{i}", 100);
        }

        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(252, response!.SubscriptionPlans.Count);
    }

    [TestMethod]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Intercept = r => r.RequestUri!.AbsolutePath == "/site.json" ? FakeMaxio.Status(HttpStatusCode.Forbidden) : null;

        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(2, response!.SubscriptionPlans.Count);
        Assert.IsNull(response.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    [DataRow("https://proxy.example/maxio/v1")]
    [DataRow("https://proxy.example/maxio/v1/")]
    public async Task UsesBaseUrlVerbatimWhenSet(string baseUrl)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        _maxio.Intercept = _ => FakeMaxio.Status(HttpStatusCode.OK, "[]");

        await CreateClient().GetAsync("api/subscription-plans");

        CollectionAssert.Contains(_maxio.Requests.Select(r => r.RequestUri!.GetLeftPart(UriPartial.Path)).ToArray(),
            "https://proxy.example/maxio/v1/product_families/handle:test-family/products.json");
    }

    [TestMethod]
    public async Task SubscribesAndReflectsSubscriptionInAccount()
    {
        var client = CreateClient();
        var before = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.Customers.Count);

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
        Assert.AreEqual("pro", created.PlanHandle);
        Assert.AreEqual("pro name", created.PlanName);
        Assert.AreEqual(299.00m, created.Price);
        Assert.AreEqual("USD", created.Currency);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T16:43:17+05:00"), created.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", _maxio.Customers.Single()["email"]!.GetValue<string>());

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Id, mine!.Subscriptions.Single().Id);

        var others = await CreateClient(token: ApiTokenHelper.GetAdminUserToken()).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RepeatedSubscribeReturnsExistingSubscription()
    {
        var client = CreateClient();
        var first = await ReadIdAsync(await SubscribeAsync(client, "pro"));

        var repeat = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(first, await ReadIdAsync(repeat));
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        var client = CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, (await Task.WhenAll(responses.Select(ReadIdAsync))).Distinct().Count());
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task WaitsForSubscriptionStillBeingCreatedByAnotherRequest()
    {
        var client = CreateClient();
        await SubscribeAsync(client, "pro");
        _maxio.Subscriptions.Single()["state"] = "pending";
        var lookups = 0;
        _maxio.Intercept = r =>
        {
            if (r.RequestUri!.AbsolutePath == "/subscriptions/lookup.json" && ++lookups == 2)
            {
                _maxio.Subscriptions.Single()["state"] = "active";
            }
            return null;
        };

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("active", (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription.State);
    }

    [TestMethod]
    public async Task CanResubscribeAfterCancellation()
    {
        var client = CreateClient();
        var first = await ReadIdAsync(await SubscribeAsync(client, "pro"));
        _maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreNotEqual(first, await ReadIdAsync(response));
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.IsNull(mine!.Subscriptions.Single(s => s.State == "canceled").NextBillingDate);
        Assert.IsNotNull(mine.Subscriptions.Single(s => s.State == "active").NextBillingDate);
    }

    [TestMethod]
    [DataRow("past_due")]
    [DataRow("on_hold")]
    [DataRow("some_future_state")]
    public async Task DoesNotDuplicateSubscriptionThatHasNotEnded(string state)
    {
        var client = CreateClient();
        await SubscribeAsync(client, "pro");
        _maxio.Subscriptions.Single()["state"] = state;

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesWhenCreateSucceedsButResponseIsLost()
    {
        _maxio.InterceptAfter = r => r.Method == HttpMethod.Post ? FakeMaxio.Status(HttpStatusCode.BadGateway) : null;

        var response = await SubscribeAsync(CreateClient(), "pro");

        Assert.IsTrue(response.IsSuccessStatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{not json", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"card-only\"}", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsInvalidSubscribeWithoutWritingToMaxio(string body, HttpStatusCode expected)
    {
        _maxio.AddProduct("card-only", 500, requireCreditCard: true);

        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse(_maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task SurfacesMaxioValidationErrors()
    {
        _maxio.Intercept = r => r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? FakeMaxio.Status(HttpStatusCode.UnprocessableEntity, """{"errors":["Something is not allowed."]}""")
            : null;

        var response = await SubscribeAsync(CreateClient(), "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Something is not allowed.");
    }

    [TestMethod]
    public async Task RetriesTransientReadFailures()
    {
        var failures = 0;
        _maxio.Intercept = r => r.RequestUri!.AbsolutePath == "/customers/lookup.json" && failures++ < 2
            ? FakeMaxio.Status(HttpStatusCode.ServiceUnavailable)
            : null;

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(3, failures);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithoutDetailsWhenMaxioRejectsCredentials()
    {
        _maxio.Intercept = _ => FakeMaxio.Status(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio"));
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:Subdomain")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public async Task OnlySubscriptionEndpointsAreUnavailableWhenNotConfigured(string missingKey)
    {
        _settings[missingKey] = "";
        var client = CreateClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<long> ReadIdAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription.Id;

    private HttpClient CreateClient(bool authenticated = true, string? token = null)
    {
        _application ??= new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });

        // Start on https: following the http redirect would drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        }
        return client;
    }
}
