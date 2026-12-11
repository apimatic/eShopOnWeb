using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A scripted fake Maxio site: one customer (once created) and a list of subscriptions.
/// </summary>
internal sealed class FakeMaxioSite
{
    public bool CustomerExists { get; set; }
    public ConcurrentDictionary<string, string> SubscriptionsByReference { get; } = new();

    /// <summary>Behaviour of POST /subscriptions.json; default creates the subscription.</summary>
    public Func<string, Task<HttpResponseMessage>>? OnCreateSubscription { get; set; }
    /// <summary>Behaviour of POST /customers.json; default creates the customer.</summary>
    public Func<Task<HttpResponseMessage>>? OnCreateCustomer { get; set; }
    /// <summary>When false, GET /subscriptions/lookup.json answers 404 even if the subscription exists.</summary>
    public bool LookupFindsSubscriptions { get; set; } = true;
    /// <summary>site.relationship_invoicing_enabled; null omits the field.</summary>
    public bool? RelationshipInvoicing { get; set; } = true;

    public const string Reference = "demouser@microsoft.com";

    public void Attach(MaxioStubHandler stub)
    {
        stub.Responder = async (request, body) =>
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);

            if (request.Method == HttpMethod.Get && path == "/product_families/handle:test-family/products.json")
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Products);
            }

            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                var flag = RelationshipInvoicing is null ? "" : $", \"relationship_invoicing_enabled\": {RelationshipInvoicing.Value.ToString().ToLowerInvariant()}";
                return MaxioStubHandler.Json(HttpStatusCode.OK, $$"""{ "site": { "id": 1, "subdomain": "test-site"{{flag}} } }""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return CustomerExists && query.Contains("reference=" + Reference)
                    ? MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Customer(Reference))
                    : MaxioStubHandler.Json(HttpStatusCode.NotFound, """{ "errors": ["Not Found"] }""");
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                if (OnCreateCustomer is not null)
                {
                    return await OnCreateCustomer();
                }

                CustomerExists = true;
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioPayloads.Customer(Reference));
            }

            if (request.Method == HttpMethod.Get && path == $"/customers/{MaxioPayloads.CustomerId}/subscriptions.json")
            {
                var items = SubscriptionsByReference.Values.Select(s => $$"""{ "subscription": {{s}} }""");
                return MaxioStubHandler.Json(HttpStatusCode.OK, "[" + string.Join(",", items) + "]");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var reference = MaxioPayloads.ReferenceFrom(body);
                if (OnCreateSubscription is not null)
                {
                    return await OnCreateSubscription(reference);
                }

                SubscriptionsByReference[reference] = MaxioPayloads.SubscriptionObject(reference);
                return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioPayloads.Subscription(reference));
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var reference = query.Split("reference=").Last();
                return LookupFindsSubscriptions && SubscriptionsByReference.TryGetValue(reference, out var sub)
                    ? MaxioStubHandler.Json(HttpStatusCode.OK, $$"""{ "subscription": {{sub}} }""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return MaxioStubHandler.Json(HttpStatusCode.NotFound, """{ "errors": ["unexpected route in test"] }""");
        };
    }
}

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private MaxioStubHandler _stub = null!;
    private FakeMaxioSite _site = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        _stub = new MaxioStubHandler();
        _site = new FakeMaxioSite();
        _site.Attach(_stub);
        _factory = MaxioTestHost.Create(_stub);
        _client = _factory.AuthenticatedClient(ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Subscribe(string planHandle = "eshop-pro") =>
        _client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    [TestMethod]
    public async Task Endpoints_RequireAJwt()
    {
        var anonymous = _factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" })).StatusCode);
        Assert.AreEqual(0, _stub.Requests.Count);
    }

    [TestMethod]
    public async Task Plans_ListsOfferedPlansOfTheConfiguredFamily()
    {
        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Read<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" }, body.Plans.Select(p => p.Handle).ToArray());
        Assert.IsTrue(body.IsComplete);
        var pro = body.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);

        var listCall = _stub.Requests.Single();
        StringAssert.Contains(listCall.PathAndQuery, "per_page=200");
        StringAssert.Contains(listCall.PathAndQuery, "page=1");
    }

    [TestMethod]
    public async Task Subscribe_CreatesCustomerThenSubscription_AndConfirmsPlanPriceStateNextBilling()
    {
        var response = await Subscribe();

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual("created", body.Status);
        Assert.IsNotNull(body.Subscription);
        Assert.AreEqual(MaxioPayloads.SubscriptionId, body.Subscription.Id);
        Assert.AreEqual("eshop-pro", body.Subscription.PlanHandle);
        Assert.AreEqual(299.00m, body.Subscription.Price);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T10:00:00-05:00"), body.Subscription.NextBillingAt);

        // Customer carries the eShop identity as its reference; subscription uses handle + customer id + our reference.
        var createCustomer = _stub.Requests.Single(r => r.Method == HttpMethod.Post && r.PathAndQuery == "/customers.json");
        using (var doc = JsonDocument.Parse(createCustomer.Body!))
        {
            var customer = doc.RootElement.GetProperty("customer");
            Assert.AreEqual(FakeMaxioSite.Reference, customer.GetProperty("reference").GetString());
            Assert.AreEqual(FakeMaxioSite.Reference, customer.GetProperty("email").GetString());
        }

        var createSubscription = _stub.Requests.Single(r => r.Method == HttpMethod.Post && r.PathAndQuery == "/subscriptions.json");
        using (var doc = JsonDocument.Parse(createSubscription.Body!))
        {
            var subscription = doc.RootElement.GetProperty("subscription");
            Assert.AreEqual("eshop-pro", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual(MaxioPayloads.CustomerId, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual(body.SubscriptionReference, subscription.GetProperty("reference").GetString());
            // No card is captured: Relationship Invoicing site → invoiced via remittance.
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
        }

        // And it is reflected in the account.
        var mine = await Read<MySubscriptionsResponse>(await _client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(MaxioPayloads.SubscriptionId, mine.Subscriptions.Single().Id);
        Assert.AreEqual(0, mine.PendingSubscriptions.Count);
    }

    [TestMethod]
    public async Task Subscribe_ReusesExistingCustomerFoundByReference()
    {
        _site.CustomerExists = true;

        var response = await Subscribe("basic-plan");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(0, _stub.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_StatementBasedSite_UsesInvoiceCollection()
    {
        _site.RelationshipInvoicing = false;

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);

        var create = _stub.Requests.Single(r => r.Method == HttpMethod.Post && r.PathAndQuery == "/subscriptions.json");
        using var doc = JsonDocument.Parse(create.Body!);
        Assert.AreEqual("invoice", doc.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task Subscribe_SiteArchitectureUnknown_Returns502_WithoutAnyWrite()
    {
        _site.RelationshipInvoicing = null;

        var response = await Subscribe();

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(0, _stub.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_PlanNotOfferedByTheFamily_Returns400_WithoutAnyWrite()
    {
        foreach (var handle in new[] { "no-such-plan", "needs-card", "old-plan" })
        {
            var response = await Subscribe(handle);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, handle);
        }

        Assert.AreEqual(0, _stub.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_MissingPlanHandle_Returns400()
    {
        var response = await _client.PostAsJsonAsync("api/subscriptions", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_ConcurrentDoubleSubmit_CreatesExactlyOneCustomerAndSubscription()
    {
        // Slow provider so every request overlaps the first one's create.
        _site.OnCreateSubscription = async reference =>
        {
            await Task.Delay(1500);
            _site.SubscriptionsByReference[reference] = MaxioPayloads.SubscriptionObject(reference);
            return MaxioStubHandler.Json(HttpStatusCode.Created, MaxioPayloads.Subscription(reference));
        };

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe()));

        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK),
            string.Join(",", responses.Select(r => (int)r.StatusCode)));
        foreach (var response in responses)
        {
            Assert.AreEqual(MaxioPayloads.SubscriptionId, (await Read<CreateSubscriptionResponse>(response)).Subscription!.Id);
        }
    }

    [TestMethod]
    public async Task Subscribe_Repeated_ReturnsExistingSubscription_WithoutSecondCreate()
    {
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);

        var second = await Subscribe();

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("already_subscribed", (await Read<CreateSubscriptionResponse>(second)).Status);
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_AdoptsLiveSubscriptionAlreadyHeldAtMaxio()
    {
        // e.g. created before a restart wiped the in-memory claim store
        _site.CustomerExists = true;
        _site.SubscriptionsByReference["created-earlier"] = MaxioPayloads.SubscriptionObject("created-earlier", id: 7777);

        var response = await Subscribe();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(7777, (await Read<CreateSubscriptionResponse>(response)).Subscription!.Id);
        Assert.AreEqual(0, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_ProviderRejects_Returns422WithReason_AndReleasesTheClaim()
    {
        _site.OnCreateSubscription = _ => Task.FromResult(
            MaxioStubHandler.Json(HttpStatusCode.UnprocessableEntity, """{ "errors": ["A payment profile is required."] }"""));

        var first = await Subscribe();

        Assert.AreEqual((HttpStatusCode)422, first.StatusCode);
        StringAssert.Contains(await first.Content.ReadAsStringAsync(), "A payment profile is required.");

        // Claim released: a retry reaches the provider again instead of being blocked.
        _site.OnCreateSubscription = null;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(2, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_ConnectionFailsAfterSend_SettlesByReference_WithoutResending()
    {
        // The provider applies the write, then the connection drops before the response arrives.
        _site.OnCreateSubscription = reference =>
        {
            _site.SubscriptionsByReference[reference] = MaxioPayloads.SubscriptionObject(reference);
            throw new HttpRequestException("connection reset by peer");
        };

        var response = await Subscribe();

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual(MaxioPayloads.SubscriptionId, body.Subscription!.Id);
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(1, _stub.Count(HttpMethod.Get, "/subscriptions/lookup.json"));
    }

    [TestMethod]
    public async Task Subscribe_UnconfirmableOutcome_IsPending_ThenSettledByMySubscriptions()
    {
        // The write lands at the provider, but neither re-read (lookup by reference, or the customer's
        // subscription list) can see it yet.
        _site.LookupFindsSubscriptions = false;
        var hidden = new ConcurrentDictionary<string, string>();
        _site.OnCreateSubscription = reference =>
        {
            hidden[reference] = MaxioPayloads.SubscriptionObject(reference);
            throw new HttpRequestException("connection reset by peer");
        };

        var response = await Subscribe();

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        var body = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual("pending_confirmation", body.Status);

        var pending = await Read<MySubscriptionsResponse>(await _client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(body.SubscriptionReference, pending.PendingSubscriptions.Single().SubscriptionReference);

        // A resubmit while unconfirmed does not create a second subscription.
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/subscriptions.json"));

        // Maxio now shows it: the next read settles the claim.
        foreach (var kv in hidden)
        {
            _site.SubscriptionsByReference[kv.Key] = kv.Value;
        }
        _site.LookupFindsSubscriptions = true;

        var settled = await Read<MySubscriptionsResponse>(await _client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, settled.PendingSubscriptions.Count);
        Assert.AreEqual(body.SubscriptionReference, settled.Subscriptions.Single().Reference);

        var again = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_CustomerCreateConnectionFails_SettlesByReference()
    {
        _site.OnCreateCustomer = () =>
        {
            _site.CustomerExists = true; // the write landed
            throw new HttpRequestException("connection reset by peer");
        };

        var response = await Subscribe();

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task MySubscriptions_UserWithoutBillingCustomer_ReturnsEmpty()
    {
        var response = await _client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Read<MySubscriptionsResponse>(response);
        Assert.AreEqual(0, body.Subscriptions.Count);
        Assert.AreEqual(0, _stub.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task ProviderRefusesOurCredentials_Returns502_WithoutLeakingDetails()
    {
        _stub.Responder = (_, _) => Task.FromResult(MaxioStubHandler.Json(HttpStatusCode.Unauthorized, """{ "errors": ["HTTP Basic: Access denied."] }"""));

        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("maxio.test.invalid"), text);
        Assert.IsFalse(text.Contains("MaxioAdvancedBilling"), text);
    }

    [TestMethod]
    public async Task ProviderUnavailable_Returns503()
    {
        _stub.Responder = (_, _) => throw new HttpRequestException("no route to host");

        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
