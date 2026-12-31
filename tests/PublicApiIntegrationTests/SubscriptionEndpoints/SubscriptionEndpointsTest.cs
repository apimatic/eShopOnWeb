using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "ignored-because-of-base-url",
        ["Maxio:ProductFamilyHandle"] = FakeMaxio.FAMILY,
        ["Maxio:BaseUrl"] = "https://maxio.test/api"
    };
    private WebApplicationFactory<Program>? _application;

    [TestCleanup]
    public void Cleanup() => _application?.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string path)
    {
        var client = CreateClient(token: null);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { planHandle = "pro" }) });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansAcrossPagesLeavingOutProductsWithoutHandle()
    {
        _maxio.AddProduct(null, "No handle", 1);
        for (var i = 0; i < 200; i++)
        {
            _maxio.AddProduct($"plan-{i}", $"Plan {i}", 1050);
        }

        var response = await GetAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(203, response.SubscriptionPlans.Count);
        var pro = response.SubscriptionPlans.Single(p => p.Handle == "pro");
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("EUR", pro.Currency);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(pro.RequiresPaymentMethod);
        Assert.IsTrue(response.SubscriptionPlans.Single(p => p.Handle == "card-only").RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/site.json") ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;

        var response = await GetAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.IsTrue(response.SubscriptionPlans.Count > 0);
        Assert.IsNull(response.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var response = await SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = await ReadSubscriptionAsync(response);
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual("Pro", subscription.PlanName);
        Assert.AreEqual(299.00m, subscription.Price);
        Assert.AreEqual("EUR", subscription.Currency);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 1, 31, 22, 0, 0, TimeSpan.Zero), subscription.NextBillingDate);

        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
        Assert.AreEqual("remittance", (string?)_maxio.Subscriptions.Single()["payment_collection_method"]);

        var mine = await GetAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(subscription.Id, mine.Subscriptions.Single().Id);

        var others = await GetAsync<ListMySubscriptionsResponse>("api/my-subscriptions", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, others.Subscriptions.Count);
    }

    [TestMethod]
    public async Task UsesBaseUrlVerbatimAndBasicAuthentication()
    {
        await SubscribeAsync("pro");

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x"));
        Assert.IsTrue(_maxio.Requests.All(r => r.Uri.AbsoluteUri.StartsWith("https://maxio.test/api/") && r.Authorization == expected));
    }

    [TestMethod]
    public async Task DerivesBaseAddressFromSubdomainWithoutBaseUrl()
    {
        _settings["Maxio:BaseUrl"] = "";
        _settings["Maxio:Subdomain"] = "some-site";
        _maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual("https://some-site.chargify.com/customers/lookup.json", _maxio.Requests[0].Uri.GetLeftPart(UriPartial.Path));
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndSubscription()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync("pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsSubscriptionOfCompetingInstanceThatWonTheRace()
    {
        _maxio.BeforeCreateSubscription = request => _maxio.AddSubscription(request);

        var response = await SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual((long)_maxio.Subscriptions.Single()["id"]!, (await ReadSubscriptionAsync(response)).Id);
    }

    [TestMethod]
    public async Task WaitsForSubscriptionThatACompetingInstanceIsStillCreating()
    {
        _maxio.BeforeCreateSubscription = request => _maxio.AddSubscription(request)["state"] = "pending";
        var lookups = 0;
        _maxio.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json") && ++lookups == 2)
            {
                _maxio.Subscriptions.Single()["state"] = "active";
            }
            return null;
        };

        var response = await SubscribeAsync("pro");

        Assert.AreEqual("active", (await ReadSubscriptionAsync(response)).State);
    }

    [TestMethod]
    public async Task RecoversWhenResponsesToWritesAreLost()
    {
        _maxio.LoseCreateResponsesWith = HttpStatusCode.InternalServerError;

        var response = await SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow("canceled", true)]
    [DataRow("expired", true)]
    [DataRow("past_due", false)]
    [DataRow("on_hold", false)]
    public async Task ResubscribesOnlyOnceTheSubscriptionHasEnded(string state, bool createsAnother)
    {
        await SubscribeAsync("pro");
        _maxio.Subscriptions.Single()["state"] = state;

        var response = await SubscribeAsync("pro");

        Assert.AreEqual(createsAnother ? HttpStatusCode.Created : HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(createsAnother ? 2 : 1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task DoesNotReportNextBillingDateForSubscriptionsThatAreNotRenewed()
    {
        await SubscribeAsync("pro");
        await SubscribeAsync("basic");
        _maxio.Subscriptions[0]["state"] = "canceled";
        _maxio.Subscriptions[1]["cancel_at_end_of_period"] = true;

        var mine = await GetAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(2, mine.Subscriptions.Count);
        Assert.IsTrue(mine.Subscriptions.All(s => s.NextBillingDate == null));
    }

    [DataTestMethod]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RefusesPlansThatCannotBeSubscribedTo(string? planHandle, HttpStatusCode expected)
    {
        var response = await SubscribeAsync(planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task PassesOnWhyMaxioRejectedTheSubscription()
    {
        _maxio.Intercept = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, System.Text.Json.Nodes.JsonNode.Parse("""{"errors":["Some reason."]}""")!)
            : null;

        var response = await SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Some reason.");
    }

    [TestMethod]
    public async Task RetriesReadsThatFailTransiently()
    {
        var failures = 2;
        _maxio.Intercept = _ => failures-- > 0 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(3, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithoutDetailsWhenMaxioDeniesAccess()
    {
        _maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        var response = await CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio"));
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenNotConfiguredWhileTheCatalogKeepsWorking()
    {
        _settings["Maxio:ApiKey"] = "";
        var client = CreateClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }

    private HttpClient CreateClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private HttpClient CreateClient(string? token)
    {
        _application ??= new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_settings));
            builder.ConfigureTestServices(services => services.AddHttpClient(MaxioServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });

        // Starting out on https avoids the redirect to it, which would drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private Task<HttpResponseMessage> SubscribeAsync(string? planHandle)
        => CreateClient().PostAsJsonAsync("api/subscriptions", new { planHandle });

    private async Task<T> GetAsync<T>(string path, string? token = null)
    {
        var response = await CreateClient(token ?? ApiTokenHelper.GetNormalUserToken()).GetAsync(path);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync()).FromJson<T>()!;
    }

    private static async Task<SubscriptionDto> ReadSubscriptionAsync(HttpResponseMessage response)
        => (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription!;
}
