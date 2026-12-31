using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string CreateCustomer = "POST /customers.json";
    private const string CreateSubscription = "POST /subscriptions.json";

    private readonly string _user = BillingApi.NewUser();
    private BillingApi _api = new();

    [TestCleanup]
    public void Cleanup() => _api.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string route)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "plan-pro" });
        }

        var response = await _api.ClientFor(null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _api.Maxio.Calls.Count);
    }

    [TestMethod]
    public async Task ListsOnlyPlansThatCanBeSubscribedTo()
    {
        var archived = FakeMaxio.Product("old", "Old", 100);
        archived["archived_at"] = "2020-01-01T00:00:00Z";
        var withoutHandle = FakeMaxio.Product("x", "No handle", 100);
        withoutHandle["handle"] = null;
        _api.Maxio.Products.AddRange(new[] { archived, withoutHandle });

        var model = await _api.ClientFor(_user).GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "plan-pro", "plan-basic" }, model!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.IsFalse(model.IsTruncated);
        var pro = model.SubscriptionPlans[0];
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual("month", pro.IntervalUnit);
    }

    [TestMethod]
    public async Task UsesConfiguredBaseUrlVerbatimAndApiKey()
    {
        await _api.ClientFor(_user).GetAsync("api/subscription-plans");

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-api-key:x"));
        Assert.IsTrue(_api.Maxio.Calls.All(c => c.Uri.AbsoluteUri.StartsWith("http://maxio.invalid/base/")));
        Assert.IsTrue(_api.Maxio.Calls.All(c => c.Authorization == expected));
    }

    [TestMethod]
    public async Task StillListsPlansWhenSiteSettingsCannotBeRead()
    {
        _api.Maxio.Intercept = op => op == "GET /site.json" ? FakeMaxio.Json(HttpStatusCode.Forbidden, "{}") : null;

        var model = await _api.ClientFor(_user).GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(2, model!.SubscriptionPlans.Count);
        Assert.IsNull(model.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    public async Task TellsCallerWhenPlanListWasCutShort()
    {
        _api.Maxio.Products.AddRange(Enumerable.Range(0, 198).Select(i => FakeMaxio.Product($"p{i}", $"P{i}", 100)));

        var model = await _api.ClientFor(_user).GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var subscribe = await _api.SubscribeAsync(_user, "not-in-the-part-we-read");

        Assert.IsTrue(model!.IsTruncated);
        Assert.AreEqual(HttpStatusCode.BadGateway, subscribe.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndShowsItInMySubscriptions()
    {
        var response = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.AreEqual("created", model!.Result);
        Assert.AreEqual("plan-pro", model.Subscription!.PlanHandle);
        Assert.AreEqual("Pro", model.Subscription.PlanName);
        Assert.AreEqual(299m, model.Subscription.Price);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2031-02-01T00:00:00Z"), model.Subscription.NextBillingDate);

        var mine = await MySubscriptionsAsync(_user);
        Assert.AreEqual(model.Subscription.Id, mine.Single().Id);
        Assert.AreEqual(0, (await MySubscriptionsAsync(BillingApi.NewUser())).Count);
    }

    [TestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task AsksForInvoiceInTheTermsOfTheSitesArchitecture(bool relationshipInvoicing, string expected)
    {
        _api.Maxio.RelationshipInvoicing = relationshipInvoicing;

        await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(expected, (string?)SentSubscription()["payment_collection_method"]);
    }

    [TestMethod]
    public async Task DoesNotSidestepAPlansPaymentMethodRequirement()
    {
        _api.Maxio.Products[0]["require_credit_card"] = true;

        await _api.SubscribeAsync(_user, "plan-pro");

        Assert.IsNull(SentSubscription()["payment_collection_method"]);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _api.SubscribeAsync(_user, "plan-pro")));

        Assert.AreEqual(1, _api.Maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/subscriptions.json"));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var ids = await Task.WhenAll(responses.Select(async r => (await r.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription!.Id));
        Assert.AreEqual(1, ids.Distinct().Count());
    }

    [TestMethod]
    public async Task ConcurrentRequestsForDifferentPlansShareOneCustomer()
    {
        var responses = await Task.WhenAll(_api.SubscribeAsync(_user, "plan-pro"), _api.SubscribeAsync(_user, "plan-basic"));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(2, (await MySubscriptionsAsync(_user)).Count);
    }

    [TestMethod]
    public async Task UserNameCasingDoesNotCreateAnotherCustomer()
    {
        await _api.SubscribeAsync(_user, "plan-pro");
        var response = await _api.SubscribeAsync(_user.ToUpperInvariant(), "plan-pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/customers.json"));
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        await _api.SubscribeAsync(_user, "plan-pro");
        _api.Maxio.SetAllStates("canceled");

        var response = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var references = _api.Maxio.Calls.Where(c => c.Path == "/subscriptions.json")
            .Select(c => (string?)JsonNode.Parse(c.Body!)!["subscription"]!["reference"]).ToList();
        Assert.AreEqual(2, references.Distinct().Count());
        var mine = await MySubscriptionsAsync(_user);
        Assert.AreEqual("active,canceled", string.Join(",", mine.Select(s => s.State)));
        Assert.IsNull(mine[1].NextBillingDate);
    }

    [TestMethod]
    public async Task SubscriptionOnHoldBlocksASecondOne()
    {
        await _api.SubscribeAsync(_user, "plan-pro");
        _api.Maxio.SetAllStates("on_hold");

        var response = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscriptionStillBeingCreatedIsNotReportedAsSubscribed()
    {
        _api = new BillingApi(new BillingTimings { DuplicateWait = TimeSpan.FromSeconds(1), DuplicatePollInterval = TimeSpan.FromMilliseconds(50) });
        await _api.SubscribeAsync(_user, "plan-pro");
        _api.Maxio.SetAllStates("pending");

        var response = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("  ", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RefusesPlanThatIsNotOfferedBeforeWritingAnything(string? planHandle, HttpStatusCode expected)
    {
        var response = await _api.SubscribeAsync(_user, planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse(_api.Maxio.Calls.Any(c => c.Method == "POST"));
    }

    [TestMethod]
    [DataRow("{bad")]
    [DataRow("")]
    public async Task UnreadableBodyIsTheCallersFault(string body)
    {
        var response = await _api.ClientFor(_user).PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    [DataRow(CreateCustomer)]
    [DataRow(CreateSubscription)]
    public async Task AnswerLostAfterTheWriteLandedIsStillASuccess(string operation)
    {
        _api.Maxio.AfterWrite = op => { if (op == operation) throw new HttpRequestException("connection reset"); };

        var response = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(null)]
    public async Task SubscriptionWriteWithUnknownOutcomeIsPendingUntilSettledAndNeverResent(HttpStatusCode? failure)
    {
        _api = new BillingApi(new BillingTimings { ClaimLease = TimeSpan.FromSeconds(3) });
        _api.Maxio.Intercept = op => op != CreateSubscription ? null
            : failure is { } status ? FakeMaxio.Json(status, "{}") : throw new HttpRequestException("connection reset");

        var first = await _api.SubscribeAsync(_user, "plan-pro");
        _api.Maxio.Intercept = _ => null;
        var tooSoon = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, tooSoon.StatusCode);
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/subscriptions.json"));

        // Once the lease is over and Maxio still knows nothing, the write never happened and may be made again.
        await Task.Delay(TimeSpan.FromSeconds(3.2));
        await _api.SweepAsync();
        var later = await _api.SubscribeAsync(_user, "plan-pro");
        Assert.AreEqual(HttpStatusCode.Created, later.StatusCode);
    }

    [TestMethod]
    public async Task CustomerWriteWithUnknownOutcomeSaysNotSubscribed()
    {
        _api.Maxio.Intercept = op => op == CreateCustomer ? throw new HttpRequestException("connection reset") : null;

        var response = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsTrue(response.Headers.RetryAfter != null);
        Assert.AreEqual(1, _api.Maxio.Count("POST", "/customers.json"));
        Assert.AreEqual(0, _api.Maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ExpiredClaimIsTakenOverByOnlyOneOfManyRequests()
    {
        _api = new BillingApi(new BillingTimings { ClaimLease = TimeSpan.FromSeconds(2) });
        _api.Maxio.Intercept = op => op == CreateSubscription ? throw new HttpRequestException("connection reset") : null;
        await _api.SubscribeAsync(_user, "plan-pro");
        _api.Maxio.Intercept = _ => null;
        await Task.Delay(TimeSpan.FromSeconds(2.2));

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _api.SubscribeAsync(_user, "plan-pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, _api.Maxio.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task RefusalReachesTheCallerAndDoesNotBlockTheNextAttempt()
    {
        _api.Maxio.Intercept = op => op == CreateSubscription
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file."]}""") : null;

        var refused = await _api.SubscribeAsync(_user, "plan-pro");
        _api.Maxio.Intercept = _ => null;
        var next = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "No payment method was on file.");
        Assert.AreEqual(HttpStatusCode.Created, next.StatusCode);
    }

    [TestMethod]
    [DataRow("""{"errors":["Email: is invalid"]}""", "Email: is invalid")]
    [DataRow("""{"errors":{"customer":"is not allowed"}}""", "is not allowed")]
    [DataRow("""not json""", "refused")]
    public async Task CustomerRefusalIsReported(string body, string expected)
    {
        _api.Maxio.Intercept = op => op == CreateCustomer ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, body) : null;

        var response = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), expected);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.Forbidden, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    public async Task ProviderTroubleIsNotBlamedOnTheCaller(HttpStatusCode provider, HttpStatusCode expected)
    {
        _api.Maxio.Intercept = _ => FakeMaxio.Json(provider, """{"secret":"provider detail"}""");

        var response = await _api.ClientFor(_user).GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("provider detail") || body.Contains("maxio", StringComparison.OrdinalIgnoreCase), body);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError, "{}")]
    [DataRow(HttpStatusCode.OK, """{"customer":"garbage"}""")]
    public async Task FailedLookupIsNeverMistakenForHavingNoSubscriptions(HttpStatusCode status, string body)
    {
        _api.Maxio.Intercept = op => op == "GET /customers/lookup.json" ? FakeMaxio.Json(status, body) : null;

        var mine = await _api.ClientFor(_user).GetAsync("api/my-subscriptions");
        var subscribe = await _api.SubscribeAsync(_user, "plan-pro");

        Assert.AreEqual(HttpStatusCode.BadGateway, mine.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, subscribe.StatusCode);
        Assert.IsFalse(_api.Maxio.Calls.Any(c => c.Method == "POST"));
    }

    [TestMethod]
    public void DoesNotStartWithoutAnApiKey()
    {
        _api = new BillingApi(settings: new Dictionary<string, string?> { ["Maxio:ApiKey"] = " " });

        var failure = Assert.ThrowsException<OptionsValidationException>(() => _api.CreateClient());

        StringAssert.Contains(failure.Message, "Maxio:ApiKey");
    }

    private JsonNode SentSubscription() =>
        JsonNode.Parse(_api.Maxio.Calls.Single(c => c.Path == "/subscriptions.json").Body!)!["subscription"]!;

    private async Task<List<SubscriptionDto>> MySubscriptionsAsync(string userName) =>
        (await _api.ClientFor(userName).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;
}
