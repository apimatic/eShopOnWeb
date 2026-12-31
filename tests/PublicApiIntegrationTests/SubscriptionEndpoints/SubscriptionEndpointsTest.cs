using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private SubscriptionApiFactory _api = null!;
    private HttpClient _shopper = null!;

    [TestInitialize]
    public void Initialize()
    {
        _api = new SubscriptionApiFactory();
        _shopper = _api.ClientFor(NewUser());
    }

    [TestCleanup]
    public void Cleanup() => _api.Dispose();

    [TestMethod]
    public async Task RejectsAnonymousCallers()
    {
        var anonymous = _api.ClientFor(NewUser());
        anonymous.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(anonymous)).StatusCode);
        Assert.AreEqual(0, _api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamilyCheapestFirst()
    {
        var response = await _shopper.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" }, response!.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29m, response.Plans[0].Price);
        Assert.IsFalse(response.IsTruncated);

        var request = _api.Maxio.Requests.Single();
        Assert.AreEqual("maxio.invalid", request.Uri.Host);
        StringAssert.Contains(Uri.UnescapeDataString(request.Uri.AbsolutePath), "/product_families/handle:fake-family/");
        StringAssert.StartsWith(request.Authorization, "Basic ");
    }

    [TestMethod]
    public async Task SubscribingTwiceCreatesOneCustomerAndOneSubscription()
    {
        var first = await Subscribe(_shopper);
        var second = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await first.Content.ReadFromJsonAsync<SubscribeResponse>())!;
        var repeated = (await second.Content.ReadFromJsonAsync<SubscribeResponse>())!;
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription.Id);
        Assert.AreEqual("eshop-pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingDate);
        AssertOneCreateOfEach();
        StringAssert.Contains(_api.Maxio.Requests.Last(r => r.Method == HttpMethod.Post).Body,
            "\"payment_collection_method\":\"remittance\"");

        var mine = await _shopper.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        _api.Maxio.WriteDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe(_shopper)));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        AssertOneCreateOfEach();
    }

    [TestMethod]
    public async Task ACanceledSubscriptionCanBeTakenOutAgain()
    {
        await Subscribe(_shopper);
        _api.Maxio.Subscriptions.Single().State = "canceled";

        var response = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, _api.Maxio.Subscriptions.Count);
        Assert.AreEqual(1, _api.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RejectsAPlanThatIsNotOfferedBeforeWritingAnything()
    {
        var response = await Subscribe(_shopper, "someone-elses-plan");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _api.Maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task RequiresAPlanHandleAndAReadableBody()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(_shopper, " ")).StatusCode);
        var garbled = await _shopper.PostAsync("api/subscriptions",
            new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, garbled.StatusCode);
        Assert.AreEqual(0, _api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReportsARefusalAndAllowsARetry()
    {
        _api.Maxio.NextSubscriptionFault = Fault.Refuse;

        var refused = await Subscribe(_shopper);
        var retried = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Product is not available");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterCreatingTheSubscriptionIsSettledByReadingItBack()
    {
        _api.Maxio.NextSubscriptionFault = Fault.DropAfterWrite;

        var response = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        AssertOneCreateOfEach();
        Assert.IsTrue(_api.Maxio.Requests.Any(r => r.Uri.AbsolutePath == "/subscriptions/lookup.json"));
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterCreatingTheCustomerIsSettledByReadingItBack()
    {
        _api.Maxio.NextCustomerFault = Fault.DropAfterWrite;

        var response = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        AssertOneCreateOfEach();
    }

    [TestMethod]
    public async Task AnUnconfirmedSubscriptionIsNotResentUntilTheClaimExpires()
    {
        _api.Maxio.NextSubscriptionFault = Fault.DropBeforeWrite;

        var dropped = await Subscribe(_shopper);
        var tooSoon = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, dropped.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, tooSoon.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Posts("/subscriptions.json"));

        _api.Clock.Shift = SubscriptionBillingService.UnknownClaimLifetime;
        var later = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.Created, later.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task AnUnconfirmedCustomerIsNotResentUntilTheClaimExpires()
    {
        _api.Maxio.NextCustomerFault = Fault.DropBeforeWrite;

        var dropped = await Subscribe(_shopper);
        var tooSoon = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, dropped.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, tooSoon.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Posts("/customers.json"));

        _api.Clock.Shift = SubscriptionBillingService.UnknownClaimLifetime;

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(_shopper)).StatusCode);
        Assert.AreEqual(1, _api.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task CreatesAreNotRetriedByTheSdk()
    {
        _api.Maxio.NextSubscriptionFault = Fault.Unavailable;

        var response = await Subscribe(_shopper);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Posts("/subscriptions.json"));
    }

    [TestMethod]
    public async Task AShopperWithNoBillingCustomerHasNoSubscriptions()
    {
        var mine = await _shopper.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, mine!.Subscriptions.Count);
        Assert.AreEqual(0, _api.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task WithoutABaseUrlTheAddressComesFromTheSubdomain()
    {
        using var api = new SubscriptionApiFactory(new Dictionary<string, string?> { ["Maxio:BaseUrl"] = "" });

        await api.ClientFor(NewUser()).GetAsync("api/subscription-plans");

        Assert.AreEqual("https://fake-subdomain.chargify.com", api.Maxio.Requests.Single().Uri.GetLeftPart(UriPartial.Authority));
    }

    [DataTestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public void RefusesToStartWithoutRequiredSettings(string key)
    {
        using var api = new SubscriptionApiFactory(new Dictionary<string, string?> { [key] = "" });

        var error = Assert.ThrowsException<OptionsValidationException>(() => api.CreateClient());

        StringAssert.Contains(error.Message, key);
    }

    [TestMethod]
    public async Task TheStoreGrantsAClaimToOnlyOneOfManyCallers()
    {
        _api.CreateClient();
        var store = _api.Services.GetRequiredService<IBillingClaimStore>();
        var key = $"test:{Guid.NewGuid():N}";

        var granted = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(() => store.TryClaimAsync(new BillingClaim(key, $"ref-{i}", DateTimeOffset.UtcNow)))));

        Assert.AreEqual(1, granted.Count(g => g));

        var holder = (await store.FindAsync(key))!;
        await store.ReleaseAsync(key, Guid.NewGuid());
        Assert.IsNotNull(await store.FindAsync(key), "A stale token must not release someone else's claim.");
        await store.ReleaseAsync(key, holder.Token);
        Assert.IsNull(await store.FindAsync(key));
    }

    private void AssertOneCreateOfEach()
    {
        Assert.AreEqual(1, _api.Maxio.Posts("/customers.json"), "customer creates");
        Assert.AreEqual(1, _api.Maxio.Posts("/subscriptions.json"), "subscription creates");
        Assert.AreEqual(1, _api.Maxio.Customers.Count);
        Assert.AreEqual(1, _api.Maxio.Subscriptions.Count);
    }

    private static string NewUser() => $"shopper-{Guid.NewGuid():N}@example.com";

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle = "eshop-pro") =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });
}
