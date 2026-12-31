using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize() => _application = CreateApplication(FakeMaxio.ApiKey);

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    // Every Maxio setting is overridden, so that a developer's user-secrets never reach these tests.
    private WebApplicationFactory<Program> CreateApplication(string apiKey)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", apiKey);
            builder.UseSetting("Maxio:Subdomain", "");
            builder.UseSetting("Maxio:ProductFamilyHandle", FakeMaxio.FamilyHandle);
            builder.UseSetting("Maxio:BaseUrl", FakeMaxio.BaseUrl);
            builder.ConfigureServices(services => services.ConfigureHttpClientDefaults(
                http => http.ConfigurePrimaryHttpMessageHandler(() => _maxio)));
        });

    private HttpClient CreateClient(string? token)
    {
        // https up front: being redirected to it, which depends on ambient ASPNETCORE_URLS, drops the token.
        var client = _application.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private HttpClient CreateShopper() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? plan = "pro")
        => client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<List<SubscriptionDto>> GetMine(HttpClient client)
        => (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;

    [TestMethod]
    public async Task RejectsAnonymousCallers()
    {
        var client = CreateClient(null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
    }

    [TestMethod]
    public async Task RejectsTokenOfUnknownUser()
    {
        var client = CreateClient(ApiTokenHelper.CreateToken("ghost@example.com", Array.Empty<string>()));

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var response = await CreateShopper().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "card-only", "basic", "pro" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var basic = response.SubscriptionPlans[1];
        Assert.AreEqual(12.50m, basic.Price);
        Assert.AreEqual("EUR", basic.Currency);
        Assert.AreEqual("month", basic.BillingIntervalUnit);
        Assert.IsFalse(basic.RequiresPaymentMethod);
        Assert.IsTrue(response.SubscriptionPlans[0].RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateShopper();
        Assert.AreEqual(0, (await GetMine(client)).Count);

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("pro", created.Subscription!.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T10:00:00+05:00"), created.Subscription.NextBillingDate);
        Assert.AreEqual("remittance", (string?)_maxio.LastSubscriptionRequest!["payment_collection_method"]);

        Assert.AreEqual(created.Subscription.Id, (await GetMine(client)).Single().Id);
        Assert.AreEqual(0, (await GetMine(CreateClient(ApiTokenHelper.GetAdminUserToken()))).Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        // The token carries the name as typed at login, so its casing varies for one and the same user.
        var clients = new[] { CreateShopper(), CreateClient(ApiTokenHelper.CreateToken("DemoUser@Microsoft.com", Array.Empty<string>())) };

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Subscribe(clients[i % 2])));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = CreateShopper();
        await Subscribe(client);
        _maxio.CancelAll();
        Assert.IsNull((await GetMine(client)).Single().NextBillingDate);

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client)).StatusCode);

        CollectionAssert.AreEqual(new[] { "active", "canceled" }, (await GetMine(client)).Select(s => s.State).ToArray());
        Assert.AreEqual(1, _maxio.CustomerCount);
    }

    [TestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow("unknown", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    public async Task RefusesUnsuitablePlanWithoutTouchingBilling(string? plan, HttpStatusCode expected)
    {
        Assert.AreEqual(expected, (await Subscribe(CreateShopper(), plan)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.Unauthorized)]
    public async Task ReportsMaxioFailureAsUnavailableWithoutDetails(HttpStatusCode failure)
    {
        _maxio.FailWith = failure;

        var response = await CreateShopper().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new("Maxio"));
    }

    [TestMethod]
    public async Task MissingConfigurationOnlyDisablesBilling()
    {
        using var configured = _application;
        _application = CreateApplication(apiKey: "");
        var client = CreateShopper();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }
}
