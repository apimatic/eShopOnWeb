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
using Microsoft.Extensions.Http.Resilience;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "ignored-when-base-url-is-set",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = "https://billing.test/maxio"
    };
    private WebApplicationFactory<Program>? _application;

    [TestInitialize]
    public void Initialize()
    {
        _maxio.AddProduct("gold", "Gold", 29900);
        _maxio.AddProduct("silver", "Silver", 2900);
    }

    [TestCleanup]
    public void Cleanup() => _application?.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var client = CreateClient(token: null);

        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "gold" });
        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsSubscribablePlansFromConfiguredSite()
    {
        _maxio.AddProduct("old", "Old", 100, archived: true);
        _maxio.AddProduct("card", "Card", 50000, requireCreditCard: true);

        var plans = (await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans"))!.SubscriptionPlans;

        CollectionAssert.AreEqual(new[] { "silver", "gold", "card" }, plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29m, plans[0].Price);
        Assert.AreEqual("USD", plans[0].Currency);
        Assert.AreEqual("month", plans[0].IntervalUnit);
        Assert.IsTrue(plans[2].RequiresPaymentMethod);
        Assert.IsTrue(_maxio.Requests.All(r => r.StartsWith("GET https://billing.test/maxio/")), string.Join("\n", _maxio.Requests));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), _maxio.LastAuthorization);
    }

    [TestMethod]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Intercept = r => r.RequestUri!.AbsolutePath.EndsWith("/site.json") ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;

        var plans = (await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans"))!.SubscriptionPlans;

        Assert.AreEqual(2, plans.Count);
        Assert.IsNull(plans[0].Currency);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateClient();
        Assert.AreEqual(0, (await GetMineAsync(client)).Count);
        Assert.AreEqual(0, _maxio.Customers.Count, "Reading must not create a customer");

        var response = await SubscribeAsync(client, "gold");
        var body = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.IsTrue(body!.Created);
        Assert.AreEqual("gold", body.Subscription.PlanHandle);
        Assert.AreEqual("Gold", body.Subscription.PlanName);
        Assert.AreEqual(299m, body.Subscription.Price);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 31, 8, 5, 30, TimeSpan.Zero), body.Subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", (string)_maxio.Customers.Single()["email"]!);
        Assert.AreEqual(body.Subscription.Id, (await GetMineAsync(client)).Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = CreateClient();
        await client.GetAsync("api/my-subscriptions"); // start the host before racing

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SubscribeAsync(client, "gold")));
        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<CreateSubscriptionResponse>()));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, bodies.Select(b => b!.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostResponseDoesNotCauseSecondSubscription()
    {
        _maxio.LoseNextSubscriptionResponse = true;

        var response = await SubscribeAsync(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task StaysIdempotentAcrossApplicationRestart()
    {
        await SubscribeAsync(CreateClient(), "gold");
        _application!.Dispose();

        var response = await SubscribeAsync(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = CreateClient();
        await SubscribeAsync(client, "gold");
        _maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var mine = await GetMineAsync(client);
        Assert.AreEqual(2, mine.Count);
        Assert.IsNull(mine.Single(s => s.State == "canceled").NextBillingDate);
    }

    [TestMethod]
    public async Task FindsHeldPlanBeyondFirstPageOfHistory()
    {
        var client = CreateClient();
        await SubscribeAsync(client, "gold");
        var held = _maxio.Subscriptions.Single();
        _maxio.Subscriptions.Clear();
        for (var i = 0; i < 205; i++)
        {
            _maxio.AddSubscription((long)held["customer_id"]!, _maxio.Products[1], $"old-{i}", "canceled");
        }
        _maxio.Subscriptions.Add(held);

        var response = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(206, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SeparatesShoppers()
    {
        await SubscribeAsync(CreateClient(), "gold");

        var admin = CreateClient(ApiTokenHelper.GetAdminUserToken());

        Assert.AreEqual(0, (await GetMineAsync(admin)).Count);
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(admin, "gold")).StatusCode);
        Assert.AreEqual(2, _maxio.Customers.Count);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"  \"}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"card\"}", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsInvalidRequests(string json, HttpStatusCode expected)
    {
        _maxio.AddProduct("card", "Card", 50000, requireCreditCard: true);

        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReportsMaxioRejection()
    {
        _maxio.Intercept = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? FakeMaxio.Errors("internal billing detail")
            : null;

        var response = await SubscribeAsync(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal billing detail"));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.TooManyRequests)]
    [DataRow(HttpStatusCode.InternalServerError)]
    public async Task ReportsMaxioOutageAsUnavailable(HttpStatusCode maxioStatus)
    {
        _maxio.Intercept = _ => new HttpResponseMessage(maxioStatus);

        var response = await SubscribeAsync(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey", "")]
    [DataRow("Maxio:ProductFamilyHandle", "")]
    [DataRow("Maxio:BaseUrl", "not-a-url")]
    public async Task ReportsMissingConfigurationAsUnavailableWithoutBreakingCatalog(string key, string value)
    {
        _settings[key] = value;
        var client = CreateClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }

    [TestMethod]
    public async Task DerivesAddressFromSubdomainWhenBaseUrlIsNotSet()
    {
        _settings["Maxio:BaseUrl"] = "";
        _settings["Maxio:Subdomain"] = "my-site";

        await CreateClient().GetAsync("api/subscription-plans");

        Assert.IsTrue(_maxio.Requests.All(r => r.StartsWith("GET https://my-site.chargify.com/")));
    }

    private HttpClient CreateClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private HttpClient CreateClient(string? token)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(_settings));
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient(nameof(IBillingGateway))
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)
                    .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan);
                services.ConfigureAll<HttpStandardResilienceOptions>(o => o.Retry.Delay = TimeSpan.FromMilliseconds(1));
            });
        });

        // https, so that UseHttpsRedirection never redirects and drops the token
        var client = _application.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new CreateSubscriptionRequest { PlanHandle = planHandle });

    private static async Task<List<SubscriptionDto>> GetMineAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;
}
