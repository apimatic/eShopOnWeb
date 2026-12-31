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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = "http://maxio.test"
    };
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        // Overrides any Maxio settings in the developer's user secrets, and never touches the network.
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));
            builder.ConfigureServices(services => services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = _maxio)));
        });
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient CreateClient(string? token)
    {
        // HTTPS from the start, because being redirected to it would drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private HttpClient CreateUserClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<List<SubscriptionDto>> GetMySubscriptionsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var client = CreateClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client, "gold")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateUserClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        var gold = response!.SubscriptionPlans.Single(plan => plan.Handle == "gold");
        Assert.AreEqual(49.50m, gold.Price);
        Assert.AreEqual("USD", gold.Currency);
        Assert.AreEqual("month", gold.IntervalUnit);
        Assert.IsFalse(gold.RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateUserClient();
        Assert.AreEqual(0, (await GetMySubscriptionsAsync(client)).Count);

        var response = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
        Assert.IsFalse(body.AlreadySubscribed);
        Assert.AreEqual("gold", body.Subscription.PlanHandle);
        Assert.AreEqual(49.50m, body.Subscription.Price);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.IsNotNull(body.Subscription.NextBillingDate);
        Assert.AreEqual(body.Subscription.Id, (await GetMySubscriptionsAsync(client)).Single().Id);
        Assert.AreEqual(0, (await GetMySubscriptionsAsync(CreateClient(ApiTokenHelper.GetAdminUserToken()))).Count);
    }

    [TestMethod]
    public async Task CreatesOneCustomerAndSubscriptionGivenConcurrentRequests()
    {
        var client = CreateUserClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "gold")));

        Assert.AreEqual(1, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CreatesNewSubscriptionAfterPreviousOneWasCanceled()
    {
        var client = CreateUserClient();
        await SubscribeAsync(client, "gold");
        _maxio.Subscriptions[0]["state"] = "canceled";

        var response = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscriptions = await GetMySubscriptionsAsync(client);
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, subscriptions.Select(s => s.State).ToArray());
        Assert.IsNull(subscriptions[1].NextBillingDate);
        Assert.AreEqual(1, _maxio.Customers.Count);
    }

    [TestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow("unknown", HttpStatusCode.NotFound)]
    [DataRow("card", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsInvalidPlan(string? planHandle, HttpStatusCode expected)
    {
        Assert.AreEqual(expected, (await SubscribeAsync(CreateUserClient(), planHandle)).StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RejectsMalformedBody()
    {
        var response = await CreateUserClient().PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsOutageWithoutDetails()
    {
        _maxio.IsDown = true;

        var response = await CreateUserClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new("Maxio"));
    }

    [TestMethod]
    public async Task OnlyDisablesBillingWhenNotConfigured()
    {
        _settings["Maxio:ApiKey"] = "";
        var client = CreateUserClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }
}
