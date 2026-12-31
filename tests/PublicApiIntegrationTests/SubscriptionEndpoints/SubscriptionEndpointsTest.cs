#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private FakeMaxio _maxio;
    private WebApplicationFactory<Program> _application;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new FakeMaxio();
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .ConfigureTestServices(services => services
                .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RejectsAnonymousCallers(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { productHandle = "pro-plan" });
        }

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamilyUsingTheConfiguredBaseUrl()
    {
        var client = await SignInNewUserAsync();

        var response = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "basic-plan", "pro-plan" },
            response.SubscriptionPlans.Select(p => p.ProductHandle).ToArray());
        Assert.IsFalse(response.IsTruncated);
        StringAssert.StartsWith(_maxio.Requests.Single().AbsoluteUri,
            "https://maxio.invalid/base/product_families/handle%3Atest-family/products.json");
    }

    [TestMethod]
    public async Task SubscribesOnceAndReturnsTheSameSubscriptionWhenRepeated()
    {
        var client = await SignInNewUserAsync();

        var first = await SubscribeAsync(client, "pro-plan");
        var second = await SubscribeAsync(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        var repeated = await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.AreEqual(created.Subscription.SubscriptionId, repeated.Subscription.SubscriptionId);
        Assert.IsTrue(repeated.AlreadySubscribed);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(29900, created.Subscription.PriceInCents);
        Assert.IsNotNull(created.Subscription.NextBillingAt);
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
        StringAssert.Contains(_maxio.LastSubscriptionBody, "\"payment_collection_method\":\"remittance\"");

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.SubscriptionId, mine.Subscriptions.Single().SubscriptionId);
    }

    [TestMethod]
    public async Task ConcurrentSubmitsCreateOneCustomerAndOneSubscription()
    {
        var client = await SignInNewUserAsync();
        _maxio.CreateDelay = TimeSpan.FromMilliseconds(400);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync(client, "pro-plan")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SubscribesAgainAfterTheEarlierSubscriptionWasCanceled()
    {
        var client = await SignInNewUserAsync();
        await SubscribeAsync(client, "pro-plan");
        _maxio.SetState("canceled");

        var response = await SubscribeAsync(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, _maxio.SubscriptionCount);
        Assert.AreEqual(1, _maxio.CustomerCount);
    }

    [DataTestMethod]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("retired-plan", HttpStatusCode.NotFound)]
    [DataRow("", HttpStatusCode.BadRequest)]
    public async Task RejectsAPlanThatIsNotOfferedWithoutWriting(string productHandle, HttpStatusCode expected)
    {
        var client = await SignInNewUserAsync();

        var response = await SubscribeAsync(client, productHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates + _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task RecoversACustomerCreateWhoseAnswerWasLost()
    {
        var client = await SignInNewUserAsync();
        _maxio.CustomerFault = Fault.DropAfterApplying;

        var response = await SubscribeAsync(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task RecoversASubscriptionCreateWhoseAnswerWasLost()
    {
        var client = await SignInNewUserAsync();
        _maxio.SubscriptionFault = Fault.DropAfterApplying;

        var response = await SubscribeAsync(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task DoesNotSendASecondCreateWhileTheFirstIsUnconfirmed()
    {
        var client = await SignInNewUserAsync();
        _maxio.SubscriptionFault = Fault.DropBeforeApplying;

        var first = await SubscribeAsync(client, "pro-plan");
        _maxio.SubscriptionFault = Fault.None;
        var second = await SubscribeAsync(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ReportsARefusalAndLetsTheShopperTryAgain()
    {
        var client = await SignInNewUserAsync();
        _maxio.SubscriptionFault = Fault.Refuse;

        var refused = await SubscribeAsync(client, "pro-plan");
        _maxio.SubscriptionFault = Fault.None;
        var accepted = await SubscribeAsync(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "cannot be subscribed to");
        Assert.AreEqual(HttpStatusCode.Created, accepted.StatusCode);
    }

    [TestMethod]
    public async Task ListingSubscriptionsNeverCreatesACustomer()
    {
        var client = await SignInNewUserAsync();

        var response = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, response.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerCreates);
    }

    [TestMethod]
    public void RefusesToStartWithoutAnApiKey()
    {
        using var application = _application.WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, configuration) => configuration
                .AddInMemoryCollection(new Dictionary<string, string> { ["Maxio:ApiKey"] = " " })));

        var exception = Assert.ThrowsException<OptionsValidationException>(() => application.CreateClient());

        StringAssert.Contains(exception.Message, "Maxio:ApiKey is not configured.");
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string productHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { productHandle });

    // A user of its own per test, signed in through the API as a real caller would be.
    private async Task<HttpClient> SignInNewUserAsync()
    {
        var client = _application.CreateClient();
        var userName = $"{Guid.NewGuid():N}@example.com";

        using (var scope = _application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded);
        }

        var response = await client.PostAsJsonAsync("api/authenticate",
            new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await response.Content.ReadFromJsonAsync<AuthenticateResponse>()).Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }
}
