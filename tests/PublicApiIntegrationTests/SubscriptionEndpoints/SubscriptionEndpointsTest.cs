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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly WebApplicationFactory<Program> _application;

    public SubscriptionEndpointsTest()
    {
        _application = CreateApplication(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "ignored",
            ["Maxio:ProductFamilyHandle"] = FakeMaxio.Family,
            ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl
        });
    }

    // Every setting is overridden so that developer user-secrets can never lead tests to a real site.
    private WebApplicationFactory<Program> CreateApplication(Dictionary<string, string?> settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings));
            builder.ConfigureServices(services =>
                services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(WebApplicationFactory<Program>? application = null)
    {
        var client = (application ?? _application).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "gold" });
        }

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var response = await NewClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "gold", "silver", "card-only" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29.50m, response.SubscriptionPlans[1].Price);
        Assert.AreEqual("USD", response.SubscriptionPlans[1].Currency);

        var authorization = _maxio.Requests[0].Headers.Authorization!;
        Assert.AreEqual("test-key:X", Encoding.UTF8.GetString(Convert.FromBase64String(authorization.Parameter!)));
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = NewClient();
        var before = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);

        var response = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("gold", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T10:00:00+05:00"), created.Subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["reference"]);

        var after = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, after!.Subscriptions.Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = NewClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe(client, "gold")));

        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));

        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<CreateSubscriptionResponse>()));
        Assert.AreEqual(1, bodies.Select(b => b!.Subscription.Id).Distinct().Count());
        Assert.IsTrue(bodies.All(b => b!.Subscription.State == "active" && b.Subscription.NextBillingDate is not null));
    }

    [TestMethod]
    public async Task FindsExistingSubscriptionBeyondFirstPage()
    {
        var client = NewClient();
        await Subscribe(client, "silver");
        var customerId = (int)_maxio.Customers.Single()["id"]!;
        for (var i = 0; i < 230; i++)
        {
            _maxio.AddSubscription(customerId, "gold", "canceled");
        }

        _maxio.AddSubscription(customerId, "gold", "active");

        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client, "gold")).StatusCode);
    }

    [TestMethod]
    public async Task RecoversWhenResponseToSubscribeIsLost()
    {
        _maxio.DropNextSubscriptionResponse = true;

        var response = await Subscribe(NewClient(), "gold");

        Assert.IsTrue(response.IsSuccessStatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
    }

    [DataTestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    public async Task ReportsWhyPlanCannotBeSubscribedTo(string? planHandle, HttpStatusCode expected)
    {
        var response = await Subscribe(NewClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsBadRequestForMalformedBody()
    {
        var response = await NewClient().PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task RetriesFailedReads()
    {
        var failures = 2;
        _maxio.Intercept = _ => failures-- > 0 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;

        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    public async Task TranslatesMaxioFailures(HttpStatusCode fromMaxio, HttpStatusCode expected)
    {
        _maxio.Intercept = _ => new HttpResponseMessage(fromMaxio);

        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task OnlyBillingIsAffectedWhenNotConfigured()
    {
        using var application = CreateApplication(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "", ["Maxio:Subdomain"] = "", ["Maxio:ProductFamilyHandle"] = "", ["Maxio:BaseUrl"] = ""
        });
        var client = NewClient(application);

        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }
}
