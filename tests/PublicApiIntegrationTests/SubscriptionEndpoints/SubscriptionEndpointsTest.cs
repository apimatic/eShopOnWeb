using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string CustomersPath = "/customers.json";
    private const string SubscriptionsPath = "/subscriptions.json";

    private static StringContent SubscribeTo(string? productHandle) =>
        new(new JsonObject { ["productHandle"] = productHandle }.ToJsonString(), Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    // ---- authentication --------------------------------------------------------------------------

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task EveryEndpointRequiresAToken(string method, string route)
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(bearerToken: null);

        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST") request.Content = SubscribeTo("eshop-pro");
        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Calls.Count);
    }

    // ---- plans ------------------------------------------------------------------------------------

    [TestMethod]
    public async Task PlanListReturnsThePlansOfTheConfiguredFamily()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.AddProduct("retired-plan", "Retired", 100, archived: true);
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, model.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.IsFalse(model.Truncated);
        var pro = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);

        // On the wire: the configured base URL verbatim, the family addressed by handle, Basic auth of "<api key>:x".
        var call = factory.Maxio.Calls.Single();
        Assert.AreEqual("maxio.invalid", call.Host);
        Assert.AreEqual("/product_families/handle:test-family/products.json", Uri.UnescapeDataString(call.Path));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(SubscriptionApiFactory.ApiKey + ":x")), call.Authorization);
    }

    [TestMethod]
    public async Task PlanListSaysSoWhenTheCatalogIsLargerThanItReads()
    {
        using var factory = new SubscriptionApiFactory();
        for (var i = 0; i < 2000; i++) factory.Maxio.AddProduct($"plan-{i}", $"Plan {i}", 100);
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await ReadAsync<ListSubscriptionPlansResponse>(response);
        Assert.IsTrue(model.Truncated, "the response must say the list was cut short");
        Assert.AreEqual(2000, model.SubscriptionPlans.Count);
        Assert.AreEqual(10, factory.Maxio.Calls.Count, "the page cap bounds the read");
    }

    [TestMethod]
    public async Task PlanListReportsAMissingFamilyAsOurFaultNotAsAnEmptyList()
    {
        using var factory = new SubscriptionApiFactory().WithSetting("Maxio:ProductFamilyHandle", "no-such-family");
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public async Task TheSubdomainIsUsedWhenNoBaseUrlIsConfigured()
    {
        using var factory = new SubscriptionApiFactory()
            .WithSetting("Maxio:BaseUrl", "")
            .WithSetting("Maxio:Subdomain", "acme-site");
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("acme-site.chargify.com", factory.Maxio.Calls.Single().Host);
    }

    // ---- startup fail-fast --------------------------------------------------------------------------

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public void TheHostRefusesToStartWhenASettingIsBlank(string key)
    {
        using var factory = new SubscriptionApiFactory().WithSetting(key, "  ");

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateApiClient(null));

        StringAssert.Contains(ex.Message, key);
        Assert.IsFalse(ex.Message.Contains(SubscriptionApiFactory.ApiKey), "a validation message must never echo a secret");
    }

    [TestMethod]
    public void TheHostRefusesToStartWithNeitherSubdomainNorBaseUrl()
    {
        using var factory = new SubscriptionApiFactory()
            .WithSetting("Maxio:BaseUrl", "")
            .WithSetting("Maxio:Subdomain", "");

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateApiClient(null));

        StringAssert.Contains(ex.Message, "Maxio:Subdomain");
    }

    [TestMethod]
    public void TheHostRefusesToStartWhenTheBaseUrlIsNotAUrl()
    {
        using var factory = new SubscriptionApiFactory().WithSetting("Maxio:BaseUrl", "not a url");

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateApiClient(null));

        StringAssert.Contains(ex.Message, "Maxio:BaseUrl");
    }

    // ---- subscribe: validation -------------------------------------------------------------------

    [TestMethod]
    public async Task SubscribeRequiresAPlanHandle()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo(null));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Calls.Count);
    }

    [TestMethod]
    public async Task SubscribeRejectsAPlanTheShopDoesNotOfferBeforeWritingAnything()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo("someone-elses-plan"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsTrue(factory.Maxio.Calls.All(c => c.Method == HttpMethod.Get && c.Path.Contains("product_families")),
            "only the plan list may be read");
        Assert.AreEqual(0, factory.Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task SubscribeRejectsAPlanThatNeedsAPaymentMethod()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.AddProduct("card-plan", "Card Plan", 500, requireCreditCard: true);
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo("card-plan"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Count(HttpMethod.Post, CustomersPath));
    }

    // ---- subscribe: the hero flow ----------------------------------------------------------------

    [TestMethod]
    public async Task SubscribeCreatesTheCustomerAndTheSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.AreEqual(CreateSubscriptionResponse.StatusCreated, model.Status);
        Assert.IsNotNull(model.Subscription);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-23T10:00:00Z"), model.Subscription.NextBillingAt);

        var customerReference = BillingReferences.ForCustomer("demouser@microsoft.com");
        var customerBody = JsonNode.Parse(factory.Maxio.Calls.Single(c => c.Method == HttpMethod.Post && c.Path == CustomersPath).Body!)!["customer"]!;
        Assert.AreEqual(customerReference, (string?)customerBody["reference"]);
        Assert.AreEqual("demouser@microsoft.com", (string?)customerBody["email"]);
        Assert.AreEqual("demouser", (string?)customerBody["first_name"]);
        Assert.IsFalse(string.IsNullOrWhiteSpace((string?)customerBody["last_name"]));

        var subscriptionBody = JsonNode.Parse(factory.Maxio.Calls.Single(c => c.Method == HttpMethod.Post && c.Path == SubscriptionsPath).Body!)!["subscription"]!;
        Assert.AreEqual("eshop-pro", (string?)subscriptionBody["product_handle"]);
        Assert.AreEqual(BillingReferences.ForSubscription(customerReference, "eshop-pro"), (string?)subscriptionBody["reference"]);
        Assert.AreEqual("remittance", (string?)subscriptionBody["payment_collection_method"]);
        Assert.IsNotNull((int?)subscriptionBody["customer_id"]);
        Assert.IsNull(subscriptionBody["credit_card_attributes"], "no payment data is ever sent");
    }

    [TestMethod]
    public async Task SubscribingAgainReturnsTheSameSubscriptionAndWritesNothing()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var first = await ReadAsync<CreateSubscriptionResponse>(await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro")));
        var secondResponse = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = await ReadAsync<CreateSubscriptionResponse>(secondResponse);
        Assert.AreEqual(CreateSubscriptionResponse.StatusExisting, second.Status);
        Assert.AreEqual(first.Subscription!.Id, second.Subscription!.Id);
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, CustomersPath));
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, SubscriptionsPath));
    }

    [TestMethod]
    public async Task ADoubleClickCreatesExactlyOneCustomerAndOneSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.WriteDelay = TimeSpan.FromMilliseconds(300); // both requests are in flight together
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());
        await client.GetAsync("api/subscription-plans"); // warm the host so the two posts really overlap

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro")),
            client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro")),
            client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro")));

        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, CustomersPath), "one customer write");
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, SubscriptionsPath), "one subscription write");
        Assert.AreEqual(1, factory.Maxio.CustomerCount);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);

        CollectionAssert.AreEquivalent(
            new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        var models = await Task.WhenAll(responses.Select(ReadAsync<CreateSubscriptionResponse>));
        Assert.AreEqual(1, models.Select(m => m.Subscription!.Id).Distinct().Count(), "every click sees the same subscription");
    }

    [TestMethod]
    public async Task TwoPlansGiveTwoSubscriptionsOnOneCustomer()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var pro = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));
        var basic = await client.PostAsync("api/subscriptions", SubscribeTo("basic-plan"));

        Assert.AreEqual(HttpStatusCode.Created, pro.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, basic.StatusCode);
        Assert.AreEqual(1, factory.Maxio.CustomerCount);
        Assert.AreEqual(2, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task AfterARestartTheSubscriptionMaxioAlreadyHoldsIsFoundNotDuplicated()
    {
        var maxio = new FakeMaxio();
        long subscriptionId;
        using (var beforeRestart = new SubscriptionApiFactory(maxio))
        {
            var created = await beforeRestart.CreateApiClient(ApiTokenHelper.GetNormalUserToken())
                .PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));
            subscriptionId = (await ReadAsync<CreateSubscriptionResponse>(created)).Subscription!.Id;
        }

        // A new host with an empty claim store: exactly what the in-memory database gives after a restart.
        using var afterRestart = new SubscriptionApiFactory(maxio);
        var response = await afterRestart.CreateApiClient(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(subscriptionId, (await ReadAsync<CreateSubscriptionResponse>(response)).Subscription!.Id);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, CustomersPath));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, SubscriptionsPath));
    }

    // ---- subscribe: writes whose outcome is unknown ----------------------------------------------

    [TestMethod]
    [DataRow(CustomersPath)]
    [DataRow(SubscriptionsPath)]
    public async Task WhenTheAnswerToAWriteIsLostTheWriteIsConfirmedByReadingBack(string writePath)
    {
        using var factory = new SubscriptionApiFactory();
        // The write lands at Maxio, then the connection dies before the answer arrives.
        factory.Maxio.After = call =>
        {
            if (call.Method == HttpMethod.Post && call.Path == writePath) throw new HttpRequestException("connection reset");
        };
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, "the subscription exists, so the caller is told so");
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, writePath), "the write is never sent twice");
        Assert.AreEqual(1, factory.Maxio.CustomerCount);
        Assert.AreEqual(1, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    [DataRow(CustomersPath)]
    [DataRow(SubscriptionsPath)]
    public async Task WhenAWriteNeverArrivesTheCallerIsToldItIsPendingAndNothingIsResent(string writePath)
    {
        using var factory = new SubscriptionApiFactory();
        // The connection dies before Maxio sees the write.
        factory.Maxio.Before = call =>
            call.Method == HttpMethod.Post && call.Path == writePath ? throw new HttpRequestException("connection reset") : null;
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, "unknown is not the same as failed");
        Assert.AreEqual(CreateSubscriptionResponse.StatusPending, (await ReadAsync<CreateSubscriptionResponse>(response)).Status);
        Assert.IsTrue(response.Headers.Contains("Retry-After"));
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, writePath), "one send, no retry of a write");

        // An immediate retry must not write either: the earlier attempt may still land.
        factory.Maxio.Before = null;
        var retry = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, writePath));
        Assert.AreEqual(0, factory.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task AServerErrorOnCreateIsTreatedAsUnknownNotAsFailure()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Before = call =>
            call.Method == HttpMethod.Post && call.Path == SubscriptionsPath ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, SubscriptionsPath));
    }

    [TestMethod]
    public async Task ATemporarilyUnavailableAnswerDoesNotMakeTheSdkResendTheWrite()
    {
        using var factory = new SubscriptionApiFactory();
        // 503 is a status the SDK resends even a POST on by default; the integration turns that off.
        factory.Maxio.Before = call =>
            call.Method == HttpMethod.Post && call.Path == SubscriptionsPath ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(1, factory.Maxio.Count(HttpMethod.Post, SubscriptionsPath));
    }

    // ---- subscribe: definite refusals ------------------------------------------------------------

    [TestMethod]
    public async Task AProviderRejectionIsPassedOnAndDoesNotBlockTheNextAttempt()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Before = call => call.Method == HttpMethod.Post && call.Path == SubscriptionsPath
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Plan is not available right now") })
            : null;
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var rejected = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "Plan is not available right now");

        // The claim was released with the refusal, so the next attempt is free to create.
        factory.Maxio.Before = null;
        var accepted = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Created, accepted.StatusCode);
    }

    [TestMethod]
    public async Task RefusedCredentialsAreOurProblemAndLeakNothing()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Before = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode, "the shopper is not the one who is unauthenticated");
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("maxio.invalid") || body.Contains(SubscriptionApiFactory.ApiKey) || body.Contains("MaxioAdvancedBilling"),
            "no host, key or SDK type name in a response");
    }

    [TestMethod]
    public async Task AnUnreachableProviderOnAReadIsReportedAsUnavailable()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.Before = _ => throw new HttpRequestException("no route to host");
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsTrue(response.Headers.Contains("Retry-After"));
    }

    // ---- my subscriptions --------------------------------------------------------------------------

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWhoNeverSubscribedAndCreatesNothing()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadAsync<ListMySubscriptionsResponse>(response)).Subscriptions.Count);
        Assert.IsTrue(factory.Maxio.Calls.All(c => c.Method == HttpMethod.Get));
        Assert.AreEqual(0, factory.Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task MySubscriptionsShowsOnlyTheCallersSubscriptions()
    {
        using var factory = new SubscriptionApiFactory();
        var shopper = factory.CreateApiClient(ApiTokenHelper.GetNormalUserToken());
        var admin = factory.CreateApiClient(ApiTokenHelper.GetAdminUserToken());
        await shopper.PostAsync("api/subscriptions", SubscribeTo("eshop-pro"));
        await admin.PostAsync("api/subscriptions", SubscribeTo("basic-plan"));

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await shopper.GetAsync("api/my-subscriptions"));

        var subscription = mine.Subscriptions.Single();
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(2, factory.Maxio.CustomerCount);
    }
}
