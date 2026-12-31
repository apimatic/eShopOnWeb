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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeBillingGateway _billing = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(_billing)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateShopperClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        var plan = response!.SubscriptionPlans.Single();
        Assert.AreEqual("pro", plan.Handle);
        Assert.AreEqual(299m, plan.Price);
        Assert.AreEqual("month", plan.IntervalUnit);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateShopperClient();
        Assert.AreEqual(0, (await GetMySubscriptionsAsync(client)).Subscriptions.Count);

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription!;
        Assert.AreEqual("Pro Plan", created.PlanName);
        Assert.AreEqual(299m, created.Price);
        Assert.AreEqual("active", created.State);
        Assert.IsNotNull(created.NextBillingDate);

        var mine = (await GetMySubscriptionsAsync(client)).Subscriptions.Single();
        Assert.AreEqual(created.Id, mine.Id);
        CollectionAssert.AreEqual(new[] { "eshop:demouser@microsoft.com" }, _billing.Customers.Keys);
    }

    [TestMethod]
    public async Task CreatesOneCustomerAndSubscriptionForConcurrentRequests()
    {
        var client = CreateShopperClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<CreateSubscriptionResponse>()));
        Assert.AreEqual(1, bodies.Select(b => b!.Subscription!.Id).Distinct().Count());
        Assert.AreEqual(1, _billing.Customers.Count);
        Assert.AreEqual(1, _billing.SubscriptionCount);
    }

    [TestMethod]
    public async Task DoesNotShowSubscriptionsOfOthers()
    {
        await SubscribeAsync(CreateShopperClient(), "pro");

        var others = await GetMySubscriptionsAsync(CreateClient(ApiTokenHelper.GetAdminUserToken()));

        Assert.AreEqual(0, others.Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow("""{"planHandle":"unknown"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{", HttpStatusCode.BadRequest)]
    public async Task RejectsInvalidRequests(string body, HttpStatusCode expected)
    {
        var response = await CreateShopperClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _billing.Customers.Count);
    }

    [TestMethod]
    public async Task PassesOnReasonOfRejection()
    {
        _billing.Failure = new BillingRejectedException("No payment method was on file.");

        var response = await SubscribeAsync(CreateShopperClient(), "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file.");
    }

    [TestMethod]
    public async Task HidesDetailsOfOutages()
    {
        _billing.Failure = new BillingUnavailableException("internal detail");

        var response = await SubscribeAsync(CreateShopperClient(), "pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail", StringComparison.Ordinal));
    }

    private HttpClient CreateShopperClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    // Over https, because a redirect from http would drop the token.
    private HttpClient CreateClient() => _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private HttpClient CreateClient(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle)
    {
        return client.PostAsJsonAsync("api/subscriptions", new CreateSubscriptionRequest { PlanHandle = planHandle });
    }

    private static async Task<ListMySubscriptionsResponse> GetMySubscriptionsAsync(HttpClient client)
    {
        return (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!;
    }
}
