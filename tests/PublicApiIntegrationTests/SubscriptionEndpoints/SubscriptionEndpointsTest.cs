using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly List<IDisposable> _disposables = new();

    [TestCleanup]
    public void Cleanup() => _disposables.ForEach(d => d.Dispose());

    [TestMethod]
    public async Task AllEndpointsRequireAToken()
    {
        var client = CreateFactory().CreateClient(HttpsOnly);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "pro-test" })).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamily()
    {
        var client = await SignedInClientAsync(CreateFactory());

        var json = await ReadJsonAsync(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        var pro = json.GetProperty("plans").EnumerateArray().First();
        Assert.AreEqual("pro-test", pro.GetProperty("productHandle").GetString());
        Assert.AreEqual(299m, pro.GetProperty("price").GetDecimal());
        Assert.AreEqual("month", pro.GetProperty("intervalUnit").GetString());
        Assert.IsFalse(json.GetProperty("isTruncated").GetBoolean());
        StringAssert.Contains(Uri.UnescapeDataString(_maxio.Requests.Single()), "/product_families/handle:test-family/");
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var client = await SignedInClientAsync(CreateFactory());

        var empty = await ReadJsonAsync(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);
        Assert.AreEqual(0, empty.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _maxio.CustomerCreates, "Reading must never create a customer.");

        var created = await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
        var subscription = created.GetProperty("subscription");
        Assert.AreEqual("pro-test", subscription.GetProperty("productHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("2027-01-23T10:00:00-05:00", subscription.GetProperty("nextBillingDate").GetString());
        Assert.IsFalse(created.GetProperty("alreadySubscribed").GetBoolean());
        StringAssert.Contains(_maxio.Bodies.Last(), "\"payment_collection_method\":\"remittance\"");

        var mine = await ReadJsonAsync(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);
        Assert.AreEqual(subscription.GetProperty("id").GetInt32(),
            mine.GetProperty("subscriptions")[0].GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task RepeatingASubscribeReturnsTheSameSubscription()
    {
        var client = await SignedInClientAsync(CreateFactory());

        var first = await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
        var second = await ReadJsonAsync(await SubscribeAsync(client, "PRO-TEST"), HttpStatusCode.OK);

        Assert.IsTrue(second.GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(Id(first), Id(second));
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        _maxio.WriteDelay = TimeSpan.FromMilliseconds(300);
        var client = await SignedInClientAsync(CreateFactory());

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "pro-test")));

        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
        var outcomes = await Task.WhenAll(responses.Select(async r => $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}"));
        var all = string.Join(Environment.NewLine, outcomes);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created), all);
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK), all);
    }

    [TestMethod]
    public async Task ASecondPlanIsASeparateSubscriptionForTheSameCustomer()
    {
        var client = await SignedInClientAsync(CreateFactory());

        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
        await ReadJsonAsync(await SubscribeAsync(client, "basic-test"), HttpStatusCode.Created);

        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(2, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ACanceledPlanCanBeSubscribedAgain()
    {
        var client = await SignedInClientAsync(CreateFactory());
        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
        _maxio.Subscriptions.Single().State = "canceled";

        var mine = await ReadJsonAsync(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);
        Assert.AreEqual(JsonValueKind.Null, mine.GetProperty("subscriptions")[0].GetProperty("nextBillingDate").ValueKind);

        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
        Assert.AreEqual(2, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task RejectsPlansItDoesNotOfferWithoutWritingAnything()
    {
        var client = await SignedInClientAsync(CreateFactory());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(client, "someone-elses-plan")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(client, "")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsync("api/subscriptions", new StringContent("{ nope", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates + _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task PassesProviderValidationErrorsOnAndAllowsANewAttempt()
    {
        var client = await SignedInClientAsync(CreateFactory());
        _maxio.Override = (request, _) => IsSubscriptionCreate(request)
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "A payment method is required" } })
            : null;

        var rejected = await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.UnprocessableEntity);
        StringAssert.Contains(rejected.GetProperty("Message").GetString(), "A payment method is required");

        _maxio.Override = null;
        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task AFailedCreateIsSentOnce(HttpStatusCode providerStatus)
    {
        var client = await SignedInClientAsync(CreateFactory());
        _maxio.Override = (request, _) => IsSubscriptionCreate(request) ? new HttpResponseMessage(providerStatus) : null;

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync(client, "pro-test")).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task AConnectionLostAfterTheCreateWasAppliedStillReportsTheSubscription()
    {
        var client = await SignedInClientAsync(CreateFactory());
        _maxio.Override = (request, maxio) =>
        {
            if (!IsSubscriptionCreate(request))
            {
                return null;
            }

            maxio.Apply(request.Content!.ReadAsStringAsync().Result);
            throw new HttpRequestException("connection reset");
        };

        var created = await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);

        Assert.AreEqual(_maxio.Subscriptions.Single().Id, Id(created));
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task AnUnconfirmedCreateIsNotRepeatedUntilTheClaimExpires()
    {
        var timings = new SubscriptionBillingTimings { ClaimExpiry = TimeSpan.FromSeconds(3) };
        var client = await SignedInClientAsync(CreateFactory(timings));
        _maxio.Override = (request, _) => IsSubscriptionCreate(request) ? throw new HttpRequestException("connection reset") : null;

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync(client, "pro-test")).StatusCode);
        _maxio.Override = null;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync(client, "pro-test")).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);

        await Task.Delay(timings.ClaimExpiry);
        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
        Assert.AreEqual(2, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task AConnectionLostWhileCreatingTheCustomerIsSettledByReference()
    {
        var client = await SignedInClientAsync(CreateFactory());
        var lost = false;
        _maxio.Override = (request, _) =>
        {
            if (!lost && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/customers.json")
            {
                lost = true;
                throw new HttpRequestException("connection reset");
            }

            return null;
        };

        var failed = await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.ServiceUnavailable);
        StringAssert.Contains(failed.GetProperty("Message").GetString(), "No subscription was created");
        Assert.AreEqual(0, _maxio.SubscriptionCreates);

        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
    }

    [TestMethod]
    public async Task AConnectionLostAfterTheCustomerWasCreatedDoesNotCreateAnother()
    {
        var client = await SignedInClientAsync(CreateFactory());
        var lost = false;
        _maxio.Override = (request, maxio) =>
        {
            if (!lost && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/customers.json")
            {
                lost = true;
                maxio.ApplyCustomer(request.Content!.ReadAsStringAsync().Result);
                throw new HttpRequestException("connection reset");
            }

            return null;
        };

        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);

        Assert.AreEqual(1, _maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        var client = await SignedInClientAsync(CreateFactory());
        var fullPage = Enumerable.Range(0, 200)
            .Select(i => new { product = new { id = i, handle = $"plan-{i}", name = $"Plan {i}" } })
            .ToArray();
        _maxio.Override = (_, _) => FakeMaxio.Json(HttpStatusCode.OK, fullPage);

        var json = await ReadJsonAsync(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        Assert.IsTrue(json.GetProperty("isTruncated").GetBoolean());
        Assert.AreEqual(10, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task AClaimLeftByACrashedRequestExpires()
    {
        var factory = CreateFactory(new SubscriptionBillingTimings { PendingClaimWait = TimeSpan.FromMilliseconds(500) });
        var (client, userName) = await SignedInUserAsync(factory);
        var claims = factory.Services.GetRequiredService<IBillingClaimStore>();
        var key = $"subscription:eshop:{userName}:pro-test";

        Assert.IsTrue(await claims.TryAddAsync(new BillingClaim(key, "running", DateTimeOffset.UtcNow)));
        Assert.IsFalse(await claims.TryAddAsync(new BillingClaim(key, "second", DateTimeOffset.UtcNow)));
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync(client, "pro-test")).StatusCode);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);

        await claims.ReleaseAsync(key, "running");
        Assert.IsTrue(await claims.TryAddAsync(new BillingClaim(key, "crashed", DateTimeOffset.UtcNow.AddHours(-1))));
        await ReadJsonAsync(await SubscribeAsync(client, "pro-test"), HttpStatusCode.Created);
    }

    [TestMethod]
    public async Task ProviderFailuresDoNotLeakInternals()
    {
        var client = await SignedInClientAsync(CreateFactory());
        _maxio.Override = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("http", StringComparison.OrdinalIgnoreCase), body);
        Assert.IsFalse(body.Contains("Exception"), body);
    }

    [TestMethod]
    public async Task UsesTheBaseUrlVerbatimWhenSet()
    {
        var client = await SignedInClientAsync(CreateFactory(baseUrl: "https://billing.example.test:8443/maxio"));

        await client.GetAsync("api/subscription-plans");

        StringAssert.StartsWith(_maxio.RequestUris.Single().AbsoluteUri,
            "https://billing.example.test:8443/maxio/product_families/");
    }

    [TestMethod]
    public async Task DerivesTheHostFromTheSubdomainOtherwise()
    {
        var client = await SignedInClientAsync(CreateFactory(baseUrl: ""));

        await client.GetAsync("api/subscription-plans");

        StringAssert.StartsWith(_maxio.RequestUris.Single().Host, "test-site.");
    }

    [DataTestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    [DataRow("Maxio:Subdomain")]
    public void RefusesToStartWithoutRequiredSettings(string missing)
    {
        var factory = CreateFactory(baseUrl: "", blankKey: missing);

        var exception = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(
            () => factory.CreateClient());
        StringAssert.Contains(exception.Message, missing);
    }

    private static WebApplicationFactoryClientOptions HttpsOnly => new() { BaseAddress = new Uri("https://localhost") };

    private WebApplicationFactory<Program> CreateFactory(SubscriptionBillingTimings? timings = null,
        string baseUrl = "https://maxio.example.test", string? blankKey = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "not-a-real-key",
            ["Maxio:Subdomain"] = "test-site",
            ["Maxio:ProductFamilyHandle"] = "test-family",
            ["Maxio:BaseUrl"] = baseUrl
        };
        if (blankKey is not null)
        {
            settings[blankKey] = "";
        }

        var root = new WebApplicationFactory<Program>();
        var factory = root.WithWebHostBuilder(builder =>
        {
            // Added after the app's own sources, so developer secrets never reach the tests.
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
                if (timings is not null)
                {
                    services.AddSingleton(timings);
                }
            });
        });

        _disposables.Add(root);
        return factory;
    }

    private static async Task<HttpClient> SignedInClientAsync(WebApplicationFactory<Program> factory)
        => (await SignedInUserAsync(factory)).Client;

    /// <summary>A new user per test: the in-memory database is shared by every host in the process.</summary>
    private static async Task<(HttpClient Client, string UserName)> SignedInUserAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(HttpsOnly);
        var userName = $"shopper-{Guid.NewGuid():N}@example.test";

        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded);
        }

        var signIn = await ReadJsonAsync(await client.PostAsJsonAsync("api/authenticate",
            new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD }), HttpStatusCode.OK);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", signIn.GetProperty("token").GetString());

        return (client, userName);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string productHandle)
        => client.PostAsJsonAsync("api/subscriptions", new { productHandle });

    private static bool IsSubscriptionCreate(HttpRequestMessage request)
        => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json";

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    private static int Id(JsonElement response) => response.GetProperty("subscription").GetProperty("id").GetInt32();
}
