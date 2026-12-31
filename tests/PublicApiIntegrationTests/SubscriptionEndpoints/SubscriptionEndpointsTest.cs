using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresToken(string method, string route)
    {
        using var api = new SubscriptionApi();
        var request = new HttpRequestMessage(new HttpMethod(method), route) { Content = JsonContent.Create(new { planHandle = "gold" }) };

        var response = await api.CreateClient(null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamilyWithoutArchivedOnes()
    {
        using var api = new SubscriptionApi();

        var response = await ReadAsync<ListSubscriptionPlansResponse>(await api.Client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        CollectionAssert.AreEqual(new[] { "gold", "silver" }, response.SubscriptionPlans.Select(p => p.Handle).ToArray());
        var silver = response.SubscriptionPlans[1];
        Assert.AreEqual(29.50m, silver.Price);
        Assert.AreEqual("EUR", silver.Currency);
        Assert.AreEqual("month", silver.IntervalUnit);
        Assert.IsFalse(response.IsTruncated);
    }

    [TestMethod]
    public async Task ReportsWhenPlanCatalogIsLargerThanItReads()
    {
        using var api = new SubscriptionApi();
        var fullPage = "[" + string.Join(",", Enumerable.Repeat("""{"product":{"handle":"p","name":"P"}}""", 200)) + "]";
        api.Maxio.Before = r => r.RequestUri!.AbsolutePath.EndsWith("products.json") ? FakeMaxio.Json(HttpStatusCode.OK, fullPage) : null;

        var response = await ReadAsync<ListSubscriptionPlansResponse>(await api.Client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        Assert.IsTrue(response.IsTruncated);
        Assert.AreEqual(10, api.Maxio.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("products.json")));
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        using var api = new SubscriptionApi();
        Assert.AreEqual(0, (await MineAsync(api)).Subscriptions.Count);

        var created = await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);

        Assert.AreEqual("created", created.Status);
        Assert.AreEqual("gold", created.Subscription!.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);
        Assert.AreEqual(created.Subscription.Id, (await MineAsync(api)).Subscriptions.Single().Id);

        var customer = api.Maxio.LastPost("/customers.json")["customer"]!;
        Assert.AreEqual(api.UserName, customer["email"]!.GetValue<string>());
        Assert.AreEqual(BillingReferences.ForCustomer(api.UserName), customer["reference"]!.GetValue<string>());
        Assert.IsTrue(api.Claims().All(c => c.Status == BillingClaimStatus.Completed));
    }

    [DataTestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task BillsByInvoiceBecauseNoCardIsCaptured(bool relationshipInvoicing, string expected)
    {
        using var api = new SubscriptionApi();
        api.Maxio.RelationshipInvoicing = relationshipInvoicing;

        await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);

        Assert.AreEqual(expected, api.Maxio.LastPost("/subscriptions.json")["subscription"]!["payment_collection_method"]!.GetValue<string>());
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow(" ")]
    [DataRow("unknown")]
    [DataRow("retired")]
    [DataRow("GOLD")]
    public async Task RefusesPlanThatIsNotOffered(string? planHandle)
    {
        using var api = new SubscriptionApi();

        await ReadAsync<ErrorDetails>(await api.SubscribeAsync(planHandle), HttpStatusCode.BadRequest);

        Assert.IsFalse(api.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task RefusesUnreadableBody()
    {
        using var api = new SubscriptionApi();

        var response = await api.Client.PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CreatesOneCustomerAndOneSubscriptionForSimultaneousRequests()
    {
        using var api = new SubscriptionApi();
        var otherCasing = api.CreateClient(api.UserName.ToUpperInvariant());

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            (i % 2 == 0 ? api.Client : otherCasing).PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" })));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, api.Maxio.CountPosts("/customers.json"));
        Assert.AreEqual(1, api.Maxio.CountPosts("/subscriptions.json"));
        Assert.AreEqual(1, (await MineAsync(api)).Subscriptions.Count);
    }

    [TestMethod]
    public async Task CreatesOneCustomerWhenDifferentPlansAreSubscribedSimultaneously()
    {
        using var api = new SubscriptionApi();

        var responses = await Task.WhenAll(api.SubscribeAsync("gold"), api.SubscribeAsync("silver"));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, api.Maxio.CountPosts("/customers.json"));
        Assert.AreEqual(2, api.Maxio.CountPosts("/subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscribesAgainAfterSubscriptionEnded()
    {
        using var api = new SubscriptionApi();
        await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);
        api.Maxio.SetState("canceled");

        await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);

        StringAssert.EndsWith(api.Maxio.LastPost("/subscriptions.json")["subscription"]!["reference"]!.GetValue<string>(), "-2");
        var ended = (await MineAsync(api)).Subscriptions.Single(s => s.State == "canceled");
        Assert.IsNull(ended.NextBillingDate);
    }

    [TestMethod]
    public async Task FindsSubscriptionWhoseConfirmationWasLost()
    {
        using var api = new SubscriptionApi();
        api.Maxio.After = r => ThrowIf(FakeMaxio.IsPost(r, "/subscriptions.json"));

        var response = await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);

        Assert.AreEqual("active", response.Subscription!.State);
        Assert.AreEqual(1, api.Maxio.CountPosts("/subscriptions.json"));
        Assert.IsTrue(api.Claims().All(c => c.Status == BillingClaimStatus.Completed));
    }

    [TestMethod]
    public async Task FindsCustomerWhoseConfirmationWasLost()
    {
        using var api = new SubscriptionApi();
        api.Maxio.After = r => ThrowIf(FakeMaxio.IsPost(r, "/customers.json"));

        await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);

        Assert.AreEqual(1, api.Maxio.CountPosts("/customers.json"));
    }

    [TestMethod]
    public async Task ReportsPendingWhenOutcomeIsUnknownAndSettlesItLater()
    {
        using var api = new SubscriptionApi(new BillingTimings { ClaimLease = TimeSpan.FromSeconds(4), SweepInterval = TimeSpan.FromMilliseconds(200) });
        api.Maxio.Before = r => { ThrowIf(FakeMaxio.IsPost(r, "/subscriptions.json")); return null; };

        var pending = await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Accepted);

        Assert.AreEqual("pending", pending.Status);
        Assert.IsNull(pending.Subscription);
        Assert.AreEqual(1, api.Maxio.CountPosts("/subscriptions.json"), "A create must not be retried.");
        Assert.AreEqual(BillingClaimStatus.Unknown, api.Claims().Single(c => c.Kind == BillingClaimKind.Subscription).Status);

        // While it is unknown whether the first create took effect, a second one must not be sent.
        await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Accepted);
        Assert.AreEqual(1, api.Maxio.CountPosts("/subscriptions.json"));

        api.Maxio.Before = _ => null;
        await EventuallyAsync(() => api.Claims().All(c => c.Kind != BillingClaimKind.Subscription));
        await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);
    }

    [TestMethod]
    public async Task PassesOnWhyBillingSystemDeclinedAndAllowsAnotherTry()
    {
        using var api = new SubscriptionApi();
        api.Maxio.Before = r => FakeMaxio.IsPost(r, "/subscriptions.json")
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""")
            : null;

        var error = await ReadAsync<ErrorDetails>(await api.SubscribeAsync("gold"), HttpStatusCode.UnprocessableEntity);

        StringAssert.Contains(error.Message, "No payment method was on file");
        api.Maxio.Before = _ => null;
        await ReadAsync<CreateSubscriptionResponse>(await api.SubscribeAsync("gold"), HttpStatusCode.Created);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    public async Task DoesNotMistakeFailedLookupForMissingCustomer(HttpStatusCode maxioStatus, HttpStatusCode expected)
    {
        using var api = new SubscriptionApi();
        api.Maxio.Before = r => r.RequestUri!.AbsolutePath == "/customers/lookup.json" ? FakeMaxio.Json(maxioStatus, "secret detail") : null;

        var error = await ReadAsync<ErrorDetails>(await api.SubscribeAsync("gold"), expected);

        Assert.IsFalse(api.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
        Assert.IsFalse(error.Message.Contains("secret detail") || error.Message.Contains("http"), error.Message);
    }

    [TestMethod]
    public async Task DoesNotMistakeUnreadableLookupForMissingCustomer()
    {
        using var api = new SubscriptionApi();
        api.Maxio.Before = r => r.RequestUri!.AbsolutePath == "/customers/lookup.json" ? FakeMaxio.Json(HttpStatusCode.OK, "{}") : null;

        await ReadAsync<ErrorDetails>(await api.SubscribeAsync("gold"), HttpStatusCode.BadGateway);

        Assert.IsFalse(api.Maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    private static void ThrowIf(bool condition)
    {
        if (condition)
        {
            throw new HttpRequestException("connection reset");
        }
    }

    private static async Task<ListMySubscriptionsResponse> MineAsync(SubscriptionApi api) =>
        await ReadAsync<ListMySubscriptionsResponse>(await api.Client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return body.FromJson<T>()!;
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(100);
        }

        Assert.IsTrue(condition());
    }
}
