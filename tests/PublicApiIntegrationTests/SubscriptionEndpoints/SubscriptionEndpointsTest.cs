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
using Microsoft.eShopWeb.Infrastructure.Billing;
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
        ["Maxio:ApiKey"] = FakeMaxio.ApiKey,
        ["Maxio:Subdomain"] = "",
        ["Maxio:ProductFamilyHandle"] = FakeMaxio.Family,
        ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl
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

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "gold" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsSellablePlansFromConfiguredSiteAndFamily()
    {
        var model = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "card-only", "silver", "gold" }, model!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(19.50m, model.SubscriptionPlans[1].Price);
        Assert.AreEqual("month", model.SubscriptionPlans[1].BillingIntervalUnit);
        Assert.IsTrue(model.SubscriptionPlans[0].RequiresPaymentMethod);

        var request = _maxio.Requests.Single();
        StringAssert.StartsWith(request.RequestUri!.ToString(), FakeMaxio.BaseUrl + "/");
        Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes(FakeMaxio.ApiKey + ":x")), request.Headers.Authorization!.Parameter);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateClient();

        var response = await SubscribeAsync(client, "gold");
        var subscription = await ReadSubscriptionAsync(response);
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("gold", subscription.PlanHandle);
        Assert.AreEqual(99m, subscription.Price);
        Assert.AreEqual("USD", subscription.Currency);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T15:45:23+05:00"), subscription.NextBillingDate);
        Assert.AreEqual(subscription.Id, mine!.Subscriptions.Single().Id);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
    }

    [TestMethod]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var client = CreateClient();

        var first = await SubscribeAsync(client, "gold");
        var second = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual((await ReadSubscriptionAsync(first)).Id, (await ReadSubscriptionAsync(second)).Id);
        AssertSingleEnrollment();
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "gold")));
        var subscriptions = await Task.WhenAll(responses.Select(ReadSubscriptionAsync));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, subscriptions.Select(s => s.Id).Distinct().Count());
        AssertSingleEnrollment();
    }

    [TestMethod]
    public async Task WaitsForSubscriptionThatIsStillBeingCreated()
    {
        var client = CreateClient();
        await SubscribeAsync(client, "gold");
        _maxio.PendingReads = 2;

        var subscription = await ReadSubscriptionAsync(await SubscribeAsync(client, "gold"));

        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
    }

    [TestMethod]
    public async Task RecoversSubscriptionWhenCreateResponseIsLost()
    {
        _maxio.LoseNextSubscriptionResponse = true;

        var response = await SubscribeAsync(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual((long)_maxio.Subscriptions.Single()["id"]!, (await ReadSubscriptionAsync(response)).Id);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = CreateClient();
        await SubscribeAsync(client, "gold");
        _maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await SubscribeAsync(client, "gold");
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, mine!.Subscriptions.Select(s => s.State).ToArray());
        Assert.IsNull(mine.Subscriptions[1].NextBillingDate);
        Assert.AreEqual(1, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task KeepsUsersSeparate()
    {
        await SubscribeAsync(CreateClient(), "gold");
        var admin = CreateClient(_application!, ApiTokenHelper.GetAdminUserToken());

        var mine = await admin.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, mine!.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.Customers.Count, "Listing must not create a customer");
    }

    [DataTestMethod]
    [DataRow("{\"planHandle\":\"unknown\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"retired\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"card-only\"}", HttpStatusCode.UnprocessableEntity)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    public async Task RejectsInvalidRequestWithoutWritingToMaxio(string body, HttpStatusCode expected)
    {
        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse(_maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway, 1)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable, 1)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable, 3)]
    public async Task HidesProviderErrorsAndRetriesTransientReads(HttpStatusCode maxioStatus, HttpStatusCode expected, int expectedCalls)
    {
        _maxio.Fail = _ => maxioStatus;

        var response = await CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("secret provider detail"));
        Assert.AreEqual(expectedCalls, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task DoesNotReplayRejectedSubscriptionCreate()
    {
        _maxio.Fail = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? HttpStatusCode.UnprocessableEntity
            : null;

        var response = await SubscribeAsync(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, _maxio.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task OnlyBillingIsUnavailableWhenNotConfigured()
    {
        _settings["Maxio:ApiKey"] = "";
        var client = CreateClient();

        var plans = await client.GetAsync("api/subscription-plans");
        var brands = await client.GetAsync("api/catalog-brands");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, brands.StatusCode);
    }

    [DataTestMethod]
    [DataRow("my-site", null, "https://my-site.chargify.com/")]
    [DataRow("my-site", "http://localhost:9000", "http://localhost:9000/")]
    [DataRow("my-site", "https://proxy.test/maxio/", "https://proxy.test/maxio/")]
    public void BaseUrlOverridesSubdomain(string subdomain, string? baseUrl, string expected)
    {
        var settings = new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);
        Assert.AreEqual(expected, settings.GetBaseAddress().ToString());
    }

    private HttpClient CreateClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private HttpClient CreateClient(string? token)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });

        return CreateClient(_application, token);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> application, string? token)
    {
        // https, because following the http-to-https redirect would drop the Authorization header.
        var client = application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new CreateSubscriptionRequest { PlanHandle = planHandle });

    private static async Task<SubscriptionDto> ReadSubscriptionAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
    }

    private void AssertSingleEnrollment()
    {
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }
}
