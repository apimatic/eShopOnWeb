using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    // One host for the class; every test gets a shopper of its own and an empty Maxio.
    private static readonly FakeMaxio _maxio = new();
    private static WebApplicationFactory<Program> _application = null!;
    private readonly string _userName = $"{Guid.NewGuid():N}@example.com";

    [ClassInitialize]
    public static void StartHost(TestContext _) =>
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services
                .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));

    [ClassCleanup]
    public static void StopHost() => _application.Dispose();

    [TestInitialize]
    public void EmptyMaxio() => _maxio.Reset();

    private static HttpClient ClientFor(string? userName)
    {
        // An https address, because following the redirect from http would drop the token.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (userName is not null)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(userName, Array.Empty<string>()));
        }

        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<CreateSubscriptionResponse> Read(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;

    private static async Task<ListMySubscriptionsResponse> Mine(HttpClient client) =>
        (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!;

    [TestMethod]
    public async Task RequiresToken()
    {
        var client = ClientFor(null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await ClientFor(_userName).GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "gold", "silver" }, response!.SubscriptionPlans.Select(plan => plan.Handle).ToArray());
        Assert.AreEqual(299m, response.SubscriptionPlans[0].Price);
        Assert.IsFalse(response.IsTruncated);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionToItsOwnerOnly()
    {
        var client = ClientFor(_userName);
        Assert.AreEqual(0, (await Mine(client)).Subscriptions.Count);

        var response = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await Read(response);
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("gold", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T12:00:00Z"), created.Subscription.NextBillingDate);
        Assert.AreEqual(created.Subscription.Id, (await Mine(client)).Subscriptions.Single().Id);
        Assert.AreEqual(0, (await Mine(ClientFor("other-" + _userName))).Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = ClientFor(_userName);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe(client, "gold")));

        Assert.AreEqual(1, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual((1, 1), (_maxio.CustomersCreated, _maxio.SubscriptionsCreated));
    }

    [TestMethod]
    public async Task FindsSubscriptionAgainAfterLocalDataIsLost()
    {
        var client = ClientFor(_userName);
        var created = await Read(await Subscribe(client, "gold"));
        using (var scope = _application.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            context.SubscriptionClaims.RemoveRange(context.SubscriptionClaims);
            await context.SaveChangesAsync();
        }

        Assert.AreEqual(created.Subscription.Id, (await Mine(client)).Subscriptions.Single().Id);
        var repeated = await Subscribe(client, "gold");
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(created.Subscription.Id, (await Read(repeated)).Subscription.Id);
        Assert.AreEqual((1, 1), (_maxio.CustomersCreated, _maxio.SubscriptionsCreated));
    }

    [TestMethod]
    public async Task AllowsSecondPlanForSameCustomer()
    {
        var client = ClientFor(_userName);

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "silver")).StatusCode);

        Assert.AreEqual((1, 2), (_maxio.CustomersCreated, _maxio.SubscriptionsCreated));
    }

    [TestMethod]
    public async Task ConfirmsSubscriptionWhoseAnswerWasLost()
    {
        _maxio.DropNextSubscriptionAnswer = true;

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(ClientFor(_userName), "gold")).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionsSent);
    }

    [TestMethod]
    public async Task SettlesUnknownOutcomeOnLaterRequestWithoutSendingAgain()
    {
        var client = ClientFor(_userName);
        _maxio.DropNextSubscriptionAnswer = true;
        _maxio.HideSubscriptions = true;

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe(client, "gold")).StatusCode);

        _maxio.HideSubscriptions = false;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionsSent);
    }

    [DataTestMethod]
    [DataRow("no-such-plan")]
    [DataRow(null)]
    public async Task RejectsPlanThatIsNotOffered(string? plan)
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(ClientFor(_userName), plan)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomersCreated);
    }

    [TestMethod]
    public async Task RejectsMissingBody()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await ClientFor(_userName).PostAsync("api/subscriptions", null)).StatusCode);
    }
}
