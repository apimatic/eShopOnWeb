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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly List<IDisposable> _applications = new();

    [TestInitialize]
    public void Initialize()
    {
        _maxio.AddProduct("pro", 29900);
        _maxio.AddProduct("basic", 2900);
    }

    [TestCleanup]
    public void Cleanup() => _applications.ForEach(application => application.Dispose());

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedGivenNoToken(string method, string path)
    {
        var client = CreateClient(token: null);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Calls.Count);
    }

    [TestMethod]
    public async Task ListsSubscribablePlansFromConfiguredSiteAndFamily()
    {
        _maxio.AddProduct("card-only", 100, requireCard: true);
        _maxio.AddProduct("retired", 100, archivedAt: "2026-01-01T00:00:00Z");
        _maxio.AddProduct(null, 100);

        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "card-only", "basic", "pro" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var pro = response.SubscriptionPlans.Last();
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(pro.RequiresPaymentMethod);
        Assert.IsTrue(response.SubscriptionPlans.First().RequiresPaymentMethod);

        var call = _maxio.Calls.First();
        StringAssert.StartsWith(call.Uri.AbsoluteUri, "https://maxio.test/base/product_families/");
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), call.Authorization);
    }

    [TestMethod]
    public async Task DerivesApiAddressFromSubdomainWhenNoBaseUrl()
    {
        await CreateClient(settings: new() { ["Maxio:BaseUrl"] = "" }).GetAsync("api/subscription-plans");

        Assert.AreEqual("test-site.chargify.com", _maxio.Calls.First().Uri.Host);
    }

    [TestMethod]
    public async Task ListsPlansBeyondTheFirstPage()
    {
        for (var i = 0; i < 250; i++)
        {
            _maxio.AddProduct($"extra-{i}", 100);
        }

        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(252, response!.SubscriptionPlans.Count);
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var client = CreateClient();
        Assert.AreEqual(0, (await GetMySubscriptionsAsync(client)).Count);

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
        Assert.AreEqual("pro", created.PlanHandle);
        Assert.AreEqual("Plan pro", created.PlanName);
        Assert.AreEqual(299.00m, created.Price);
        Assert.AreEqual("USD", created.Currency);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T16:17:02+05:00"), created.NextBillingDate);

        Assert.AreEqual(created.Id, (await GetMySubscriptionsAsync(client)).Single().Id);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
    }

    [TestMethod]
    public async Task RepeatedSubscribeReturnsTheExistingSubscription()
    {
        var client = CreateClient();
        var first = await SubscribeAsync(client, "pro");
        var second = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(await ReadIdAsync(first), await ReadIdAsync(second));
        AssertSingleEnrolment();
    }

    [TestMethod]
    public async Task ConcurrentSubscribesAcrossInstancesCreateOneCustomerAndSubscription()
    {
        var clients = new[] { CreateClient(), CreateClient(), CreateClient() };

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => SubscribeAsync(clients[i % clients.Length], "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(11, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, (await Task.WhenAll(responses.Select(ReadIdAsync))).Distinct().Count());
        AssertSingleEnrolment();
    }

    [TestMethod]
    public async Task RecoversWhenMaxioSucceedsButTheResponseIsLost()
    {
        _maxio.After = request => request.Method == HttpMethod.Post ? throw new HttpRequestException("connection reset") : null;

        var response = await SubscribeAsync(CreateClient(), "pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        AssertSingleEnrolment();
        Assert.AreEqual(1, _maxio.CountCalls(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task RetriesAFailedCreateOnceUnderTheSameUniquenessToken()
    {
        var failures = 1;
        _maxio.Before = request => IsCreateSubscription(request) && failures-- > 0 ? new(HttpStatusCode.InternalServerError) : null;

        var response = await SubscribeAsync(CreateClient(), "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        AssertSingleEnrolment();
        var tokens = _maxio.Calls.Where(c => c.Method == HttpMethod.Post && c.Uri.AbsolutePath.EndsWith("/subscriptions.json"))
            .Select(c => (string?)c.Body!["uniqueness_token"]).ToList();
        Assert.AreEqual(2, tokens.Count);
        Assert.AreEqual(1, tokens.Distinct().Count());
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = CreateClient();
        for (var i = 0; i < 3; i++)
        {
            Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(client, "pro")).StatusCode);
            _maxio.Subscriptions.Last()["state"] = "canceled";
        }

        var subscriptions = await GetMySubscriptionsAsync(client);
        Assert.AreEqual(3, subscriptions.Count);
        Assert.IsTrue(subscriptions.All(s => s.State == "canceled" && s.NextBillingDate is null));
        Assert.AreEqual(1, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task DifferentPlansAndDifferentUsersAreIndependent()
    {
        var demoUser = CreateClient();
        var admin = CreateClient(ApiTokenHelper.GetAdminUserToken());

        await SubscribeAsync(demoUser, "pro");
        await SubscribeAsync(demoUser, "basic");
        await SubscribeAsync(admin, "basic");

        Assert.AreEqual(2, _maxio.Customers.Count);
        Assert.AreEqual(2, (await GetMySubscriptionsAsync(demoUser)).Count);
        Assert.AreEqual("basic", (await GetMySubscriptionsAsync(admin)).Single().PlanHandle);
    }

    [DataTestMethod]
    [DataRow("{\"planHandle\":\"unknown\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"card-only\"}", HttpStatusCode.UnprocessableEntity)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    public async Task RefusesInvalidRequestsWithoutCreatingAnything(string body, HttpStatusCode expected)
    {
        _maxio.AddProduct("card-only", 100, requireCard: true);

        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReportsWhyMaxioDeclinedASubscriptionAndAllowsAnotherTry()
    {
        var client = CreateClient();
        _maxio.Before = request => IsCreateSubscription(request)
            ? new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"errors\":[\"Some reason\"]}") }
            : null;

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Some reason");

        _maxio.Before = null;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(client, "pro")).StatusCode);
    }

    [TestMethod]
    public async Task RetriesReadsOnTransientFailure()
    {
        var failures = 2;
        _maxio.Before = _ => failures-- > 0 ? new(HttpStatusCode.BadGateway) : null;

        var response = await CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.Unauthorized, 1)]
    [DataRow(HttpStatusCode.TooManyRequests, 1)]
    [DataRow(HttpStatusCode.ServiceUnavailable, 3)]
    public async Task ReturnsServiceUnavailableWithoutLeakingDetailsWhenMaxioFails(HttpStatusCode status, int expectedCalls)
    {
        _maxio.Before = _ => new(status) { Content = new StringContent("{\"errors\":[\"internal detail\"]}") };

        var response = await CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
        Assert.AreEqual(expectedCalls, _maxio.Calls.Count);
    }

    [DataTestMethod]
    [DataRow("Maxio:ApiKey", "")]
    [DataRow("Maxio:ProductFamilyHandle", "")]
    [DataRow("Maxio:BaseUrl", "not-a-url")]
    public async Task OnlyBillingIsUnavailableWhenMisconfigured(string key, string value)
    {
        var client = CreateClient(settings: new() { [key] = value });

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(0, _maxio.Calls.Count);
    }

    private HttpClient CreateClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private HttpClient CreateClient(Dictionary<string, string?> settings) => CreateClient(ApiTokenHelper.GetNormalUserToken(), settings);

    /// <summary>Starts a separate application instance that talks to the shared fake Maxio.</summary>
    private HttpClient CreateClient(string? token, Dictionary<string, string?>? settings = null)
    {
        var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:Subdomain"] = "test-site",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = "https://maxio.test/base/"
                });
                configuration.AddInMemoryCollection(settings ?? new());
            });
            builder.ConfigureTestServices(services =>
                services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(_maxio.CreateHandler));
        });
        _applications.Add(application);

        // Calling https directly avoids UseHttpsRedirection, as following a redirect drops the Authorization header.
        var client = application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private void AssertSingleEnrolment()
    {
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    private static bool IsCreateSubscription(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json");

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<long> ReadIdAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription.Id;

    private static async Task<List<SubscriptionDto>> GetMySubscriptionsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;
}
