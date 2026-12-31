using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class CreateSubscriptionEndpointTest
{
    private readonly FakeMaxio _maxio = new();

    [TestMethod]
    public async Task CreatesCustomerAndSubscription()
    {
        using var api = new SubscriptionApi(_maxio);

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync(response);
        Assert.AreEqual("Created", model.Outcome);
        Assert.AreEqual("pro", model.Subscription!.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(299m, model.Subscription.Price);
        Assert.AreEqual("EUR", model.Subscription.Currency);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), model.Subscription.NextBillingDate);

        var customer = _maxio.LastBody(FakeMaxio.CREATE_CUSTOMER)["customer"]!;
        Assert.AreEqual(SubscriptionApi.SHOPPER, (string?)customer["email"]);
        var subscription = _maxio.LastBody(FakeMaxio.CREATE_SUBSCRIPTION)["subscription"]!;
        Assert.AreEqual("pro", (string?)subscription["product_handle"]);
        Assert.AreEqual((int)_maxio.Customers.Single()["id"]!, (int)subscription["customer_id"]!);
        Assert.AreEqual($"{(string?)customer["reference"]}-pro-1", (string?)subscription["reference"]);
        Assert.AreEqual("remittance", (string?)subscription["payment_collection_method"]);
    }

    [TestMethod]
    public async Task CreatesOneCustomerAndOneSubscriptionForSimultaneousRequests()
    {
        using var api = new SubscriptionApi(_maxio);

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => api.SubscribeAsync("pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(11, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var models = await Task.WhenAll(responses.Select(ReadAsync));
        Assert.AreEqual(1, models.Select(m => m.Subscription!.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_CUSTOMER));
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_SUBSCRIPTION));
    }

    [TestMethod]
    public async Task ReturnsExistingSubscriptionAfterRestartAndWithOtherCasing()
    {
        CreateSubscriptionResponse first;
        using (var api = new SubscriptionApi(_maxio))
        {
            first = await ReadAsync(await api.SubscribeAsync("pro"));
        }

        using var restarted = new SubscriptionApi(_maxio);
        var response = await restarted.SubscribeAsync("pro", "DemoUser@Microsoft.com");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var second = await ReadAsync(response);
        Assert.AreEqual("AlreadySubscribed", second.Outcome);
        Assert.AreEqual(first.Subscription!.Id, second.Subscription!.Id);
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_CUSTOMER));
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_SUBSCRIPTION));
    }

    [TestMethod]
    public async Task AllowsOtherPlanAndResubscribingAfterTheEnd()
    {
        using var api = new SubscriptionApi(_maxio);
        await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("basic")).StatusCode);

        _maxio.Subscriptions[0]["state"] = "canceled";
        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        StringAssert.EndsWith((string?)_maxio.Subscriptions[2]["reference"], "-pro-2");
    }

    [TestMethod]
    [DataRow("on_hold")]
    [DataRow("past_due")]
    [DataRow("a_state_added_later")]
    public async Task DoesNotSubscribeAgainWhileSubscriptionCanResume(string state)
    {
        using var api = new SubscriptionApi(_maxio);
        await api.SubscribeAsync("pro");
        _maxio.Subscriptions[0]["state"] = state;

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(state, (await ReadAsync(response)).Subscription!.State);
    }

    [TestMethod]
    [DataRow("""{ "planHandle": "not-offered" }""", HttpStatusCode.NotFound)]
    [DataRow("""{ "planHandle": " " }""", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{ broken", HttpStatusCode.BadRequest)]
    [DataRow("", HttpStatusCode.BadRequest)]
    public async Task RefusesBadPlanWithoutWriting(string body, HttpStatusCode expected)
    {
        using var api = new SubscriptionApi(_maxio);

        var response = await api.CreateClientFor(SubscriptionApi.SHOPPER)
            .PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Count(FakeMaxio.CREATE_CUSTOMER));
    }

    [TestMethod]
    public async Task PassesRefusalOnAndAllowsAnotherTry()
    {
        _maxio.Faults[FakeMaxio.CREATE_SUBSCRIPTION] = _ => Task.FromResult(FakeMaxio.Refusal("A payment method is required."));
        using var api = new SubscriptionApi(_maxio);

        var refused = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "A payment method is required.");

        _maxio.Faults.Clear();
        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("pro")).StatusCode);
    }

    [TestMethod]
    public async Task DoesNotTrustSubscriptionThatIsStillBeingCreated()
    {
        // Maxio shows a subscription while it works on the create, then refuses it and the subscription is gone.
        var isVisible = new TaskCompletionSource();
        var refuse = new TaskCompletionSource();
        _maxio.Faults[FakeMaxio.CREATE_SUBSCRIPTION] = async create =>
        {
            create();
            isVisible.TrySetResult();
            await refuse.Task;
            _maxio.Subscriptions.Clear();
            return FakeMaxio.Refusal("Refused.");
        };
        using var api = new SubscriptionApi(_maxio);

        var first = api.SubscribeAsync("pro");
        await isVisible.Task;
        var second = api.SubscribeAsync("pro");
        await Task.Delay(1000);
        Assert.IsFalse(second.IsCompleted, "The second request must wait for the first one's outcome.");
        refuse.SetResult();

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await second).StatusCode);
    }

    [TestMethod]
    [DataRow(FakeMaxio.CREATE_CUSTOMER)]
    [DataRow(FakeMaxio.CREATE_SUBSCRIPTION)]
    public async Task SettlesWriteWhoseConnectionFailsAfterItTookEffect(string operation)
    {
        _maxio.Faults[operation] = write =>
        {
            write();
            throw new HttpRequestException("connection reset");
        };
        using var api = new SubscriptionApi(_maxio);

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual((int)_maxio.Subscriptions.Single()["id"]!, (await ReadAsync(response)).Subscription!.Id);
        Assert.AreEqual(1, _maxio.Count(operation));
    }

    [TestMethod]
    public async Task SettlesCreateWhoseAnswerCannotBeRead()
    {
        _maxio.Faults[FakeMaxio.CREATE_SUBSCRIPTION] = create =>
        {
            create();
            return Task.FromResult(FakeMaxio.Json(HttpStatusCode.Created, JsonNode.Parse("""{ "subscription": "?" }""")!));
        };
        using var api = new SubscriptionApi(_maxio);

        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_SUBSCRIPTION));
    }

    [TestMethod]
    public async Task ReportsUnknownOutcomeAsPendingAndSettlesItLater()
    {
        Func<HttpResponseMessage>? lateWrite = null;
        _maxio.Faults[FakeMaxio.CREATE_SUBSCRIPTION] = create =>
        {
            lateWrite = create;
            throw new HttpRequestException("connection reset");
        };
        using var api = new SubscriptionApi(_maxio);

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual("PendingConfirmation", (await ReadAsync(response)).Outcome);
        var pending = await ReadMineAsync(api);
        Assert.AreEqual("pro", pending.PendingSubscriptions.Single().PlanHandle);
        Assert.AreEqual(HttpStatusCode.Accepted, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_SUBSCRIPTION));

        lateWrite!();

        var settled = await ReadMineAsync(api);
        Assert.AreEqual(0, settled.PendingSubscriptions.Count);
        Assert.AreEqual("pro", settled.Subscriptions.Single().PlanHandle);
        Assert.AreEqual(HttpStatusCode.OK, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_SUBSCRIPTION));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReleasesUnknownOutcomeThatNeverTookEffect(bool readFirst)
    {
        _maxio.Faults[FakeMaxio.CREATE_SUBSCRIPTION] = _ => throw new HttpRequestException("connection reset");
        using var api = new SubscriptionApi(_maxio);
        Assert.AreEqual(HttpStatusCode.Accepted, (await api.SubscribeAsync("pro")).StatusCode);
        _maxio.Faults.Clear();

        api.Clock.Offset = TimeSpan.FromMinutes(3);

        if (readFirst)
        {
            Assert.AreEqual(0, (await ReadMineAsync(api)).PendingSubscriptions.Count);
        }

        Assert.AreEqual(HttpStatusCode.Created, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SaysNothingWasCreatedWhenCustomerIsNotConfirmed()
    {
        _maxio.Faults[FakeMaxio.CREATE_CUSTOMER] = _ => throw new HttpRequestException("connection reset");
        using var api = new SubscriptionApi(_maxio);

        var response = await api.SubscribeAsync("pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_CUSTOMER));
        Assert.AreEqual(0, _maxio.Count(FakeMaxio.CREATE_SUBSCRIPTION));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    public async Task SendsCreateOnceWhenItFails(HttpStatusCode fromMaxio, HttpStatusCode expected)
    {
        _maxio.Faults[FakeMaxio.CREATE_SUBSCRIPTION] = _ => Task.FromResult(new HttpResponseMessage(fromMaxio));
        using var api = new SubscriptionApi(_maxio);

        Assert.AreEqual(expected, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(1, _maxio.Count(FakeMaxio.CREATE_SUBSCRIPTION));
    }

    [TestMethod]
    public async Task DoesNotCreateCustomerWhenLookupFails()
    {
        _maxio.Faults[FakeMaxio.FIND_CUSTOMER] = _ => Task.FromResult(FakeMaxio.Json(HttpStatusCode.OK, JsonNode.Parse("""{ "customer": 1 }""")!));
        using var api = new SubscriptionApi(_maxio);

        Assert.AreEqual(HttpStatusCode.BadGateway, (await api.SubscribeAsync("pro")).StatusCode);
        Assert.AreEqual(0, _maxio.Count(FakeMaxio.CREATE_CUSTOMER));
    }

    private static async Task<CreateSubscriptionResponse> ReadAsync(HttpResponseMessage response)
        => (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;

    private static async Task<ListMySubscriptionsResponse> ReadMineAsync(SubscriptionApi api)
    {
        var response = await api.GetMySubscriptionsAsync();
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
    }
}
