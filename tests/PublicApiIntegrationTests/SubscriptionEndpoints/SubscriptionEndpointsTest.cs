using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle = "eshop-pro") =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    [TestMethod]
    public async Task RequiresAToken()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsLivePlansOfTheConfiguredFamily()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();

        var body = await Body(await client.GetAsync("api/subscription-plans"));

        var plans = body.GetProperty("plans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" },
            plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299.00m, plans[1].GetProperty("price").GetDecimal());
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());

        var sent = factory.Maxio.Requests.Single().Uri;
        Assert.AreEqual("maxio.test.invalid", sent.Host);
        StringAssert.Contains(Uri.UnescapeDataString(sent.AbsolutePath), "/product_families/handle:test-family/");
    }

    [TestMethod]
    public async Task DerivesTheAddressFromTheSubdomainWhenThereIsNoBaseUrl()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Settings["Maxio:BaseUrl"] = "";
        var (client, _) = await factory.NewShopperAsync();

        await client.GetAsync("api/subscription-plans");

        Assert.AreEqual("https://test-site.chargify.com",
            factory.Maxio.Requests.Single().Uri.GetLeftPart(UriPartial.Authority));
    }

    [TestMethod]
    public void RefusesToStartWithoutAnApiKey()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Settings["Maxio:ApiKey"] = " ";

        var error = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());

        StringAssert.Contains(error.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public async Task SubscribesAndConfirmsPlanPriceStateAndNextBillingDate()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, userName) = await factory.NewShopperAsync();

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await Body(response)).GetProperty("subscription");
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299.00m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero),
            subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        Assert.AreEqual(userName.ToLowerInvariant(), factory.Maxio.Customers.Keys.Single());
        StringAssert.Contains(factory.Maxio.Requests.Last(r => r.Method == HttpMethod.Post).Body,
            "\"payment_collection_method\":\"remittance\"");

        var mine = (await Body(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        Assert.AreEqual(subscription.GetProperty("id").GetInt32(), mine.EnumerateArray().Single().GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task SubscribingAgainReturnsTheSameSubscriptionHoweverTheNameWasTyped()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, userName) = await factory.NewShopperAsync();
        var first = await Body(await Subscribe(client));

        await SubscriptionApiFactory.SignInAsync(client, userName.ToUpperInvariant());
        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var second = await Body(response);
        Assert.IsTrue(second.GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(first.GetProperty("subscription").GetProperty("id").GetInt32(),
            second.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, factory.Maxio.Posts("/customers.json"));
        Assert.AreEqual(1, factory.Maxio.Posts("/subscriptions.json"));
    }

    [TestMethod]
    public async Task ADoubleClickCreatesOneCustomerAndOneSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.CreateDelay = TimeSpan.FromMilliseconds(300);
        var (client, _) = await factory.NewShopperAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client)));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, factory.Maxio.Posts("/customers.json"));
        Assert.AreEqual(1, factory.Maxio.Posts("/subscriptions.json"));
    }

    [DataTestMethod]
    [DataRow("no-such-plan")]
    [DataRow("retired-plan")]
    [DataRow("")]
    public async Task RejectsAPlanThatIsNotOfferedWithoutWriting(string planHandle)
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();

        var response = await Subscribe(client, planHandle);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(factory.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ReadingSubscriptionsNeverCreatesACustomer()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();

        var body = await Body(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, body.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, factory.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ACancelledPlanCanBeSubscribedToAgain()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();
        await Subscribe(client);
        factory.Maxio.Subscriptions.Single().State = "canceled";

        var ended = (await Body(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions")[0];
        var response = await Subscribe(client);

        Assert.AreEqual(JsonValueKind.Null, ended.GetProperty("nextBillingDate").ValueKind);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ARefusalIsReportedAndDoesNotBlockTheNextAttempt()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();
        factory.Maxio.SubscriptionRefusal = (HttpStatusCode.UnprocessableEntity, """{"errors":["A payment method is required"]}""");

        var refused = await Subscribe(client);
        factory.Maxio.SubscriptionRefusal = null;
        var accepted = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "A payment method is required");
        Assert.AreEqual(HttpStatusCode.Created, accepted.StatusCode);
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterMaxioActedIsSettledByReReading()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();
        factory.Maxio.CustomerFault = Fault.DropAfterActing;
        factory.Maxio.SubscriptionFault = Fault.DropAfterActing;

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Posts("/customers.json"));
        Assert.AreEqual(1, factory.Maxio.Posts("/subscriptions.json"));
        Assert.IsTrue(factory.Maxio.Requests.Any(r => r.Uri.AbsolutePath == "/subscriptions/lookup.json"));
    }

    [TestMethod]
    public async Task AnUnconfirmedSubscriptionIsNotSentAgainWhileItIsRecent()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();
        factory.Maxio.SubscriptionFault = Fault.DropBeforeActing;

        var first = await Subscribe(client);
        factory.Maxio.SubscriptionFault = Fault.None;
        var second = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Posts("/subscriptions.json"));
    }

    [TestMethod]
    public async Task AnUnconfirmedCustomerIsNotSentAgainWhileItIsRecent()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();
        factory.Maxio.CustomerFault = Fault.DropBeforeActing;

        var first = await Subscribe(client);
        factory.Maxio.CustomerFault = Fault.None;
        var second = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Posts("/customers.json"));
    }

    [TestMethod]
    public async Task AnAbandonedAttemptIsReleasedOnceItIsStale()
    {
        using var factory = new SubscriptionApiFactory
        {
            Timings = new SubscriptionTimings { StaleClaimAfter = TimeSpan.FromMilliseconds(200) }
        };
        var (client, _) = await factory.NewShopperAsync();
        factory.Maxio.SubscriptionFault = Fault.DropBeforeActing;
        await Subscribe(client);
        factory.Maxio.SubscriptionFault = Fault.None;
        await Task.Delay(400);

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ACustomerThatAlreadyExistsIsReused()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, userName) = await factory.NewShopperAsync();
        factory.Maxio.Customers[userName.ToLowerInvariant()] = 7;

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Posts("/customers.json"));
        Assert.AreEqual(7, factory.Maxio.Subscriptions.Single().CustomerId);
    }

    [TestMethod]
    public async Task OurOwnCredentialFailureIsNotReportedAsTheCallersAndLeaksNothing()
    {
        using var factory = new SubscriptionApiFactory();
        var (client, _) = await factory.NewShopperAsync();
        factory.Maxio.EverythingFailsWith = HttpStatusCode.Unauthorized;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("maxio.test.invalid") || text.Contains("test-api-key"), text);
    }

    [TestMethod]
    public async Task TheClaimStoreRefusesASecondClaimOnTheSameKey()
    {
        using var factory = new SubscriptionApiFactory();
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISubscriptionClaimStore>();
        var key = $"test:{Guid.NewGuid():N}";

        Assert.IsTrue(await store.TryAddAsync(new SubscriptionClaim(key, "a", DateTimeOffset.UtcNow), default));
        Assert.IsFalse(await store.TryAddAsync(new SubscriptionClaim(key, "b", DateTimeOffset.UtcNow), default));

        // A caller holding an outdated copy cannot release a claim that has since changed.
        var stale = (await store.FindAsync(key, default))!;
        var current = (await store.FindAsync(key, default))!;
        var expected = current.Version;
        current.MarkUnknown(DateTimeOffset.UtcNow);
        Assert.IsTrue(await store.TryUpdateAsync(current, expected, default));
        Assert.IsFalse(await store.TryRemoveAsync(stale, default));
    }
}
