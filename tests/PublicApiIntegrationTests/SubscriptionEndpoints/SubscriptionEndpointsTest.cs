using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsync("api/subscriptions", Body(new { planHandle }));

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Web))!;

    // ---- authentication ------------------------------------------------------------------------------

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task EveryEndpointRequiresABearerToken(string method, string route)
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(bearerToken: null);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), route)
        {
            Content = method == "POST" ? Body(new { planHandle = "plan-a" }) : null,
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    // ---- GET api/subscription-plans ------------------------------------------------------------------

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredProductFamily()
    {
        using var factory = new SubscriptionApiFactory();

        var response = await factory.CreateShopperClient().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEqual(new[] { "plan-a", "plan-b", "plan-card" }, model.Plans.Select(p => p.Handle).ToArray(),
            "archived products are not offered");
        var planA = model.Plans[0];
        Assert.AreEqual("Plan A", planA.Name);
        Assert.AreEqual(2900, planA.PriceInCents);
        Assert.AreEqual(29.00m, planA.Price);
        Assert.AreEqual(1, planA.Interval);
        Assert.AreEqual("month", planA.IntervalUnit);
        Assert.IsFalse(planA.RequiresPaymentMethod);
        Assert.IsTrue(model.Plans[2].RequiresPaymentMethod);
        Assert.IsFalse(model.Truncated);
    }

    [TestMethod]
    public async Task CallsMaxioAtTheConfiguredBaseUrlWithBasicAuthAndTheFamilyHandle()
    {
        using var factory = new SubscriptionApiFactory();

        (await factory.CreateShopperClient().GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();

        var request = factory.Maxio.Requests.Single();
        // Maxio:BaseUrl is used verbatim (scheme, host AND path prefix) — nothing is derived from a subdomain.
        StringAssert.StartsWith(request.Uri.AbsoluteUri, SubscriptionApiFactory.TestBaseUrl + "/product_families/");
        // The family is addressed by its stable handle, never by a numeric id.
        Assert.AreEqual($"handle:{SubscriptionApiFactory.TestProductFamily}",
            Uri.UnescapeDataString(request.Uri.Segments[^2].TrimEnd('/')));
        StringAssert.Contains(request.Uri.Query, "per_page=200");
        var expectedCredential = Convert.ToBase64String(Encoding.UTF8.GetBytes(SubscriptionApiFactory.TestApiKey + ":x"));
        Assert.AreEqual("Basic " + expectedCredential, request.Authorization);
    }

    [TestMethod]
    public async Task DerivesTheApiAddressFromTheSubdomainWhenNoBaseUrlIsSet()
    {
        using var factory = new SubscriptionApiFactory();
        factory.MaxioSettings["Maxio:BaseUrl"] = "";
        factory.MaxioSettings["Maxio:Subdomain"] = "acme-test";

        (await factory.CreateShopperClient().GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();

        Assert.AreEqual("acme-test.chargify.com", factory.Maxio.Requests.Single().Uri.Host);
    }

    [TestMethod]
    public async Task ReportsATruncatedCatalogInsteadOfPagingForever()
    {
        using var factory = new SubscriptionApiFactory();
        // A provider that always answers with a full page of new products never signals the end.
        var page = 0;
        factory.Maxio.Intercept = request =>
        {
            page++;
            var products = Enumerable.Range(0, 200).Select(i => new
            {
                product = new { id = page * 1000 + i, name = $"P{page}-{i}", handle = $"p{page}-{i}", price_in_cents = 100, interval = 1, interval_unit = "month" },
            });
            return MaxioStub.Raw(HttpStatusCode.OK, JsonSerializer.Serialize(products));
        };

        var response = await factory.CreateShopperClient().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        Assert.IsTrue(model.Truncated, "the caller must be told the list is partial");
        Assert.AreEqual(1000, model.Plans.Count);
        Assert.AreEqual(5, factory.Maxio.Requests.Count, "the page cap bounds the walk");
        CollectionAssert.AreEqual(new[] { "page=1", "page=2", "page=3", "page=4", "page=5" },
            factory.Maxio.Requests.Select(r => r.Uri.Query.TrimStart('?').Split('&').First(p => p.StartsWith("page="))).ToArray());
    }

    // ---- POST api/subscriptions ----------------------------------------------------------------------

    [TestMethod]
    public async Task SubscribeCreatesTheCustomerAndTheSubscriptionAndConfirmsThem()
    {
        using var factory = new SubscriptionApiFactory();

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual(CreateSubscriptionResponse.StatusCreated, model.Status);
        Assert.AreEqual("plan-a", model.PlanHandle);
        Assert.AreEqual("plan-a", model.Subscription!.PlanHandle);
        Assert.AreEqual("Plan A", model.Subscription.PlanName);
        Assert.AreEqual(29.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2026, 2, 15, 15, 0, 0, TimeSpan.Zero), model.Subscription.NextBillingAt);

        var customer = factory.Maxio.RequestsTo(HttpMethod.Post, "/customers.json").Single().Json!["customer"]!;
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["email"]);
        Assert.AreEqual("demouser", (string?)customer["first_name"]);
        Assert.IsFalse(string.IsNullOrWhiteSpace((string?)customer["last_name"]));
        var customerReference = (string?)customer["reference"];
        StringAssert.StartsWith(customerReference, "eshop-cus-");
        Assert.IsFalse(customerReference!.Contains("demouser"), "references carry no personal data");

        var subscription = factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Single().Json!["subscription"]!;
        Assert.AreEqual("plan-a", (string?)subscription["product_handle"]);
        Assert.AreEqual(customerReference, (string?)subscription["customer_reference"]);
        StringAssert.StartsWith((string?)subscription["reference"], "eshop-sub-");
        Assert.AreEqual(model.Subscription.Reference, (string?)subscription["reference"]);
        Assert.AreEqual("remittance", (string?)subscription["payment_collection_method"]);
    }

    [TestMethod]
    public async Task SubscribingAgainIsAnIdempotentReplay()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateShopperClient();
        var first = await ReadAsync<CreateSubscriptionResponse>(await SubscribeAsync(client, "plan-a"));

        var response = await SubscribeAsync(client, "plan-a");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual(CreateSubscriptionResponse.StatusAlreadySubscribed, model.Status);
        Assert.AreEqual(first.Subscription!.Id, model.Subscription!.Id);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/customers.json").Count);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count);
    }

    [TestMethod]
    public async Task ADoubleClickNeverCreatesTwoCustomersOrTwoSubscriptions()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.WriteDelay = TimeSpan.FromMilliseconds(200);
        var client = factory.CreateShopperClient();
        (await client.GetAsync("api/subscription-plans")).EnsureSuccessStatusCode(); // warm the host up

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "plan-a")));

        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/customers.json").Count, "customers created at Maxio");
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count, "subscriptions created at Maxio");
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var models = await Task.WhenAll(responses.Select(ReadAsync<CreateSubscriptionResponse>));
        Assert.AreEqual(1, models.Select(m => m.Subscription!.Id).Distinct().Count());
    }

    [TestMethod]
    public async Task AnUnknownPlanIsABadRequestAndNothingIsWritten()
    {
        using var factory = new SubscriptionApiFactory();

        // "plan-retired" exists at the provider but is archived, i.e. not offered by GET api/subscription-plans.
        foreach (var handle in new[] { "no-such-plan", "plan-retired" })
        {
            var response = await SubscribeAsync(factory.CreateShopperClient(), handle);

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "unknown_plan");
        }

        Assert.AreEqual(0, factory.Maxio.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [DataTestMethod]
    [DataRow("{}")]
    [DataRow("{\"planHandle\":\"  \"}")]
    [DataRow("")]
    [DataRow("{not json")]
    public async Task AMissingOrUnreadablePlanHandleIsABadRequest(string body)
    {
        using var factory = new SubscriptionApiFactory();

        var response = await factory.CreateShopperClient()
            .PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "invalid_request");
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task AProviderRejectionIsReturnedWithItsMessagesAndCanBeRetried()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateShopperClient();

        // No payment method is captured, so a plan that requires one is refused by the provider.
        var response = await SubscribeAsync(client, "plan-card");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "billing_rejected");
        StringAssert.Contains(body, "Payment profile: cannot be blank.");
        Assert.AreEqual(0, factory.Maxio.SubscriptionCount);

        // The claim was released: a later attempt reaches the provider again instead of being refused locally.
        await SubscribeAsync(client, "plan-card");
        Assert.AreEqual(2, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/customers.json").Count);
    }

    // ---- unknown outcomes: the connection fails on the write -----------------------------------------

    [TestMethod]
    public async Task AConnectionLostAfterCreateSubscriptionLandedIsSettledAsCreated()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = request =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json"))
            {
                factory.Maxio.Answer(request); // the provider acts on the write...
                throw new HttpRequestException("connection reset"); // ...and the reply never arrives
            }

            return null;
        };

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, "the write landed, so it must not be reported as failed");
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual("active", model.Subscription!.State);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count, "the POST is never resent");
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task AConnectionLostOnCreateSubscriptionThatCannotBeSettledIsPendingAndNeverResent()
    {
        using var factory = new SubscriptionApiFactory();
        var landLate = false;
        MaxioStub.Received? lostWrite = null;
        factory.Maxio.Intercept = request =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json") && !landLate)
            {
                lostWrite = request;
                throw new HttpRequestException("connection reset");
            }

            return null;
        };
        var client = factory.CreateShopperClient();

        // 1. The write's fate is unknown and the re-read finds nothing (yet).
        var first = await SubscribeAsync(client, "plan-a");
        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(CreateSubscriptionResponse.StatusPending, (await ReadAsync<CreateSubscriptionResponse>(first)).Status);
        Assert.IsTrue(first.Headers.Contains("Retry-After"));

        // 2. The shopper clicks again: still pending, and the subscription is NOT sent a second time.
        var second = await SubscribeAsync(client, "plan-a");
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count);

        // 3. The lost write turns out to have reached the provider after all.
        landLate = true;
        factory.Maxio.Answer(lostWrite!);
        var third = await SubscribeAsync(client, "plan-a");

        Assert.AreEqual(HttpStatusCode.OK, third.StatusCode);
        Assert.AreEqual(CreateSubscriptionResponse.StatusAlreadySubscribed, (await ReadAsync<CreateSubscriptionResponse>(third)).Status);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task AConnectionLostAfterCreateCustomerLandedIsSettledAndTheSubscribeCompletes()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = request =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/customers.json"))
            {
                factory.Maxio.Answer(request);
                throw new HttpRequestException("connection reset");
            }

            return null;
        };

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/customers.json").Count, "the POST is never resent");
        Assert.AreEqual(1, factory.Maxio.CustomerCount);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task AnUnreadableSuccessReplyToCreateSubscriptionIsSettledNotReportedAsFailed()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = request =>
        {
            if (request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json"))
            {
                factory.Maxio.Answer(request); // created at the provider...
                return MaxioStub.Raw(HttpStatusCode.Created, "{\"subscription\":\"garbled\"}"); // ...but the reply is unusable
            }

            return null;
        };

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("active", (await ReadAsync<CreateSubscriptionResponse>(response)).Subscription!.State);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count);
    }

    [TestMethod]
    public async Task ARejectionWhoseBodyDoesNotFitTheErrorModelIsStillARejection()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json")
                ? MaxioStub.Raw(HttpStatusCode.UnprocessableEntity, "{\"action_link\":\"https://example.test/3ds\"}")
                : null;

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        // The detail is lost, the status is not: the shopper gets a 422, not a 5xx they would retry forever.
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "billing_rejected");
        Assert.IsFalse(body.Contains("Deserializ"), "no SDK type names on the wire");
    }

    [TestMethod]
    public async Task AWriteIsNotResentEvenOnAStatusTheSdkWouldRetry()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/subscriptions.json")
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : null;

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        // 503 on a write: the provider may or may not have acted — settled by a re-read, reported as pending.
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count);
    }

    // ---- failure mapping -----------------------------------------------------------------------------

    [TestMethod]
    public async Task TheStoresOwnCredentialProblemIsNotBlamedOnTheShopper()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        var response = await factory.CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "billing_unavailable");
        Assert.IsFalse(body.Contains("maxio", StringComparison.OrdinalIgnoreCase), "no provider internals on the wire");
        Assert.IsFalse(body.Contains(SubscriptionApiFactory.TestApiKey));
    }

    [TestMethod]
    public async Task AnUnknownProductFamilyIsAConfigurationFaultNotACallerError()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        var response = await factory.CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public async Task ProviderRateLimitingIsServiceUnavailableWithRetryAfter()
    {
        using var factory = new SubscriptionApiFactory();
        // Only the write is throttled: a throttled GET would be retried by the SDK first.
        factory.Maxio.Intercept = request =>
            request.Method == HttpMethod.Post && request.Path.EndsWith("/customers.json")
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : null;

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsTrue(response.Headers.Contains("Retry-After"));
        Assert.AreEqual(1, factory.Maxio.RequestsTo(HttpMethod.Post, "/customers.json").Count);
    }

    [TestMethod]
    public async Task AnUnreadableCustomerLookupNeverLeadsToACreate()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Intercept = request =>
            request.Path.EndsWith("/customers/lookup.json") ? MaxioStub.Raw(HttpStatusCode.OK, "{\"customer\":\"garbled\"}") : null;

        var response = await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.RequestsTo(HttpMethod.Post, "/customers.json").Count,
            "'could not read the answer' is not 'there is no customer'");
    }

    // ---- GET api/my-subscriptions --------------------------------------------------------------------

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWhoNeverSubscribed()
    {
        using var factory = new SubscriptionApiFactory();

        var response = await factory.CreateShopperClient().GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await ReadAsync<ListMySubscriptionsResponse>(response)).Subscriptions.Count);
        Assert.AreEqual(0, factory.Maxio.Requests.Count(r => r.Method == HttpMethod.Post), "reading never creates a customer");
    }

    [TestMethod]
    public async Task MySubscriptionsReflectsWhatTheShopperSubscribedTo()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateShopperClient();
        await SubscribeAsync(client, "plan-a");
        await SubscribeAsync(client, "plan-b");

        var response = await client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var model = await ReadAsync<ListMySubscriptionsResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "plan-a", "plan-b" }, model.Subscriptions.Select(s => s.PlanHandle).ToArray());
        var planB = model.Subscriptions.Single(s => s.PlanHandle == "plan-b");
        Assert.AreEqual("active", planB.State);
        Assert.AreEqual(299.00m, planB.Price);
        Assert.AreEqual(new DateTimeOffset(2026, 2, 15, 15, 0, 0, TimeSpan.Zero), planB.NextBillingAt);
    }

    [TestMethod]
    public async Task MySubscriptionsOnlyShowsTheCallersOwnSubscriptions()
    {
        using var factory = new SubscriptionApiFactory();
        await SubscribeAsync(factory.CreateShopperClient(), "plan-a");

        var response = await factory.CreateApiClient(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await ReadAsync<ListMySubscriptionsResponse>(response)).Subscriptions.Count);
    }

    [TestMethod]
    public async Task ATokenForAUserTheStoreDoesNotKnowIsUnauthorized()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(ApiTokenHelper.GetTokenFor("ghost@example.com"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client, "plan-a")).StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }
}
