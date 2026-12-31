using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Start()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:BaseUrl", "http://maxio.test/billing-api");
            builder.ConfigureTestServices(services => services
                .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
    }

    [TestCleanup]
    public void Stop() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresABearerToken(string method, string path)
    {
        var response = await NewClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamilyFromTheOverriddenBaseAddress()
    {
        var (client, _) = await SignInAsNewShopper();

        var body = await Read(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        CollectionAssert.AreEqual(new[] { "pro", "basic", "card-only" },
            body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299m, body.GetProperty("plans")[0].GetProperty("price").GetDecimal());
        Assert.IsFalse(body.GetProperty("isTruncated").GetBoolean());
        StringAssert.StartsWith(_maxio.Requests[0].Uri.AbsoluteUri,
            "http://maxio.test/billing-api/product_families/handle%3Atest-family/products.json");
    }

    [TestMethod]
    public async Task RepeatedAndConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        var (client, userName) = await SignInAsNewShopper();

        var responses = (await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "pro")))).ToList();
        responses.Add(await Subscribe(client, "pro"));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.PostsTo("/customers.json"));
        Assert.AreEqual(1, _maxio.PostsTo("/subscriptions.json"));
        Assert.IsTrue(_maxio.Customers.ContainsKey(userName));
        StringAssert.Contains(_maxio.Requests.Single(r => r.Method == HttpMethod.Post
            && r.Uri.AbsolutePath.EndsWith("/subscriptions.json")).Body, "\"payment_collection_method\":\"remittance\"");

        var mine = await Read(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero),
            subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
    }

    [TestMethod]
    public async Task ShopperWithoutABillingCustomerHasNoSubscriptions()
    {
        var (client, _) = await SignInAsNewShopper();

        var mine = await Read(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

        Assert.AreEqual(0, mine.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    [DataRow("no-such-plan")]
    [DataRow("retired")]
    [DataRow("")]
    public async Task APlanThatIsNotOnOfferIsRefusedBeforeAnythingIsWritten(string planHandle)
    {
        var (client, _) = await SignInAsNewShopper();

        var response = await Subscribe(client, planHandle);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task AProviderRefusalIsReportedAndDoesNotBlockALaterAttempt()
    {
        var (client, _) = await SignInAsNewShopper();

        var first = await Read(await Subscribe(client, "card-only"), HttpStatusCode.UnprocessableEntity);
        var second = await Subscribe(client, "card-only");

        StringAssert.Contains(first.GetProperty("Message").GetString(), "Payment profile: cannot be blank.");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.AreEqual(2, _maxio.PostsTo("/subscriptions.json"));
        Assert.IsFalse(_maxio.Requests.Any(r => r.Body.Contains("payment_collection_method")));
    }

    [TestMethod]
    public async Task ASubscriptionCreatedBeforeTheConnectionDroppedIsRecovered()
    {
        var (client, _) = await SignInAsNewShopper();
        _maxio.SubscriptionCreation = WriteBehaviour.ActThenDropConnection;

        var body = await Read(await Subscribe(client, "pro"), HttpStatusCode.Created);

        Assert.AreEqual(_maxio.Subscriptions.Single().Id, body.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, _maxio.PostsTo("/subscriptions.json"));
    }

    [TestMethod]
    [DataRow(WriteBehaviour.DropConnection)]
    [DataRow(WriteBehaviour.ServerError)]
    public async Task AnUnconfirmedSubscriptionIsNotSentAgainAndIsPickedUpOnceItAppears(WriteBehaviour failure)
    {
        var (client, userName) = await SignInAsNewShopper();
        _maxio.SubscriptionCreation = failure;

        var first = await Subscribe(client, "pro");
        _maxio.SubscriptionCreation = WriteBehaviour.Succeed;
        var second = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.AreEqual(1, _maxio.PostsTo("/subscriptions.json"));

        // The provider turns out to have created it after all.
        var sent = _maxio.Requests.Single(r => r.Method == HttpMethod.Post
            && r.Uri.AbsolutePath.EndsWith("/subscriptions.json"));
        var reference = JsonDocument.Parse(sent.Body).RootElement
            .GetProperty("subscription").GetProperty("reference").GetString()!;
        _maxio.AddSubscription(_maxio.Customers[userName], "pro", reference);

        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client, "pro")).StatusCode);
        Assert.AreEqual(1, _maxio.PostsTo("/subscriptions.json"));
    }

    [TestMethod]
    public async Task ACustomerCreatedBeforeTheConnectionDroppedIsRecovered()
    {
        var (client, _) = await SignInAsNewShopper();
        _maxio.CustomerCreation = WriteBehaviour.ActThenDropConnection;

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.PostsTo("/customers.json"));
    }

    [TestMethod]
    public async Task TheClaimStoreLetsExactlyOneOfManyCallersThrough()
    {
        var store = _application.Services.GetRequiredService<ISubscriptionClaimStore>();
        var reference = Guid.NewGuid().ToString("N");

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            store.TryAddAsync(new SubscriptionClaim(reference, "pro", DateTimeOffset.UtcNow), default))));

        Assert.AreEqual(1, results.Count(added => added));
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public void TheHostDoesNotStartWithoutARequiredSetting(string key)
    {
        var broken = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?> { [key] = " " })));

        var failure = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(
            () => broken.CreateClient());
        StringAssert.Contains(failure.Message, key);
    }

    private HttpClient NewClient() => _application.CreateClient(
        // https, so that the redirect to it does not drop the Authorization header.
        new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private async Task<(HttpClient Client, string UserName)> SignInAsNewShopper()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = _application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var created = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(created.Succeeded);
        }

        var client = NewClient();
        // Signing in with other casing must still reach the same billing customer.
        var login = await client.PostAsJsonAsync("api/authenticate",
            new { username = userName.ToUpperInvariant(), password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await Read(login, HttpStatusCode.OK)).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return (client, userName);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode expected)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, content);
        return JsonDocument.Parse(content).RootElement.Clone();
    }
}
