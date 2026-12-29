using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

/// <summary>
/// Drives SubscriptionService over a stateful fake Maxio behind the SDK's HttpClient seam:
/// repeats, plan/ownership checks, and provider-failure drills (503, dropped connection, failing last call).
/// </summary>
[TestClass]
public class SubscriptionServiceTests
{
    private static readonly Subscriber Alice = new("user-alice", "alice@example.com", "alice");

    public enum Fault { None, Http503, Drop, Http500 }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        public Fault WriteFault = Fault.None;
        public Fault WriteFaultAfterLanding = Fault.None;   // the write lands, then the answer is lost / 5xx
        public int ReadFailuresBeforeSuccess;               // GET answered 503 this many times first
        public string? FailPathFragment;                    // any request on this path answers 500
        public Dictionary<int, (string Handle, string State)> Subs = new();
        private int _nextId = 100;
        private bool _customerExists;

        public int Writes => Calls.Count(c => !c.StartsWith("GET"));
        public int Posts(string frag) => Calls.Count(c => c.StartsWith("POST") && c.Contains(frag));

        private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private string SubJson(int id) =>
            $"{{\"subscription\":{{\"id\":{id},\"state\":\"{Subs[id].State}\",\"product_price_in_cents\":2900," +
            $"\"product\":{{\"id\":1,\"handle\":\"{Subs[id].Handle}\",\"name\":\"{Subs[id].Handle}\",\"price_in_cents\":2900,\"product_family\":{{\"id\":1,\"handle\":\"test-family\"}}}}}}}}";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add($"{request.Method} {path}");
            var isWrite = request.Method != HttpMethod.Get;

            if (FailPathFragment is not null && path.Contains(FailPathFragment))
                return Task.FromResult(Json(HttpStatusCode.InternalServerError, "{}"));

            if (!isWrite && ReadFailuresBeforeSuccess > 0)
            {
                ReadFailuresBeforeSuccess--;
                return Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{}"));
            }

            if (isWrite && WriteFault != Fault.None)
            {
                if (WriteFault == Fault.Drop) throw new HttpRequestException("connection reset");
                return Task.FromResult(Json(WriteFault == Fault.Http503 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.InternalServerError, "{}"));
            }

            HttpResponseMessage response;
            if (path.EndsWith("/products.json"))
                response = Json(HttpStatusCode.OK,
                    "[{\"product\":{\"id\":1,\"handle\":\"eshop-pro\",\"name\":\"Pro\",\"price_in_cents\":29900}}," +
                    "{\"product\":{\"id\":2,\"handle\":\"basic-plan\",\"name\":\"Basic\",\"price_in_cents\":2900}}]");
            else if (path.EndsWith("/customers/lookup.json"))
                response = _customerExists && request.RequestUri!.Query.Contains("user-alice") ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":7,\"reference\":\"user-alice\"}}")
                                           : Json(HttpStatusCode.NotFound, "{}");
            else if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            {
                _customerExists = true;
                response = Json(HttpStatusCode.Created, "{\"customer\":{\"id\":7,\"reference\":\"user-alice\"}}");
            }
            else if (path.EndsWith("/customers/7/subscriptions.json"))
                response = Json(HttpStatusCode.OK, "[" + string.Join(",", Subs.Keys.Select(SubJson)) + "]");
            else if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                var id = _nextId++;
                Subs[id] = ("eshop-pro", "active");
                response = Json(HttpStatusCode.Created, SubJson(id));
            }
            else if (path.EndsWith("/migrations.json"))
            {
                var id = int.Parse(path.Split('/')[^2]);
                Subs[id] = ("basic-plan", Subs[id].State);
                response = Json(HttpStatusCode.OK, SubJson(id));
            }
            else if (request.Method == HttpMethod.Delete && path.StartsWith("/subscriptions/"))
            {
                var id = int.Parse(path.Split('/')[^1].Replace(".json", ""));
                Subs[id] = (Subs[id].Handle, "canceled");
                response = Json(HttpStatusCode.OK, SubJson(id));
            }
            else
                response = Json(HttpStatusCode.NotFound, "{}");

            // The write has landed at the provider, but the caller never learns it.
            if (isWrite && WriteFaultAfterLanding != Fault.None)
            {
                if (WriteFaultAfterLanding == Fault.Drop) throw new HttpRequestException("connection reset after landing");
                return Task.FromResult(Json(HttpStatusCode.InternalServerError, "{}"));
            }
            return Task.FromResult(response);
        }
    }

    private static (SubscriptionService Service, FakeMaxio Maxio) Create()
    {
        var maxio = new FakeMaxio();
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "test-family", BaseUrl = "http://maxio.invalid" };
        var options = new MaxioAdvancedBillingClientOptions();
        MaxioServiceCollectionExtensions.ConfigureOptions(options, settings);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(1), MaxJitter = TimeSpan.Zero };
        var client = new MaxioAdvancedBillingClient(new HttpClient(maxio) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var service = new SubscriptionService(client, Options.Create(settings), NullLogger<SubscriptionService>.Instance, TimeSpan.FromSeconds(20));
        return (service, maxio);
    }

    private static async Task<SubscriptionException> ExpectFailure(Task t)
    {
        try { await t; }
        catch (SubscriptionException ex) { return ex; }
        Assert.Fail("expected a SubscriptionException");
        return null!;
    }

    // ------------------------------------------------------------------ happy path & repeats

    [TestMethod]
    public async Task Subscribe_twice_is_one_provider_write_and_both_callers_succeed()
    {
        var (svc, maxio) = Create();
        var a = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        var b = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        Assert.AreEqual(a.SubscriptionId, b.SubscriptionId);
        Assert.AreEqual(1, maxio.Posts("/subscriptions.json"));
        Assert.AreEqual(1, maxio.Posts("/customers.json"));
        Assert.AreEqual("active", b.State);
    }

    [TestMethod]
    public async Task Concurrent_double_click_creates_one_subscription()
    {
        var (svc, maxio) = Create();
        var results = await Task.WhenAll(
            svc.SubscribeAsync(Alice, "eshop-pro", default), svc.SubscribeAsync(Alice, "eshop-pro", default));
        Assert.AreEqual(results[0].SubscriptionId, results[1].SubscriptionId);
        Assert.AreEqual(1, maxio.Posts("/subscriptions.json"));
    }

    [TestMethod]
    public async Task Switch_twice_then_cancel_twice_each_succeeds_with_one_write()
    {
        var (svc, maxio) = Create();
        var sub = await svc.SubscribeAsync(Alice, "eshop-pro", default);

        var s1 = await svc.SwitchAsync(Alice, sub.SubscriptionId, "basic-plan", default);
        var s2 = await svc.SwitchAsync(Alice, sub.SubscriptionId, "basic-plan", default);
        Assert.AreEqual("basic-plan", s1.PlanHandle);
        Assert.AreEqual("basic-plan", s2.PlanHandle);
        Assert.AreEqual(1, maxio.Posts("/migrations.json"));

        var c1 = await svc.CancelAsync(Alice, sub.SubscriptionId, default);
        var c2 = await svc.CancelAsync(Alice, sub.SubscriptionId, default);
        Assert.AreEqual("canceled", c1.State);
        Assert.AreEqual("canceled", c2.State);
        Assert.AreEqual(1, maxio.Calls.Count(c => c.StartsWith("DELETE")));

        // a new intent after the record ended is carried out again
        var again = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        Assert.AreNotEqual(sub.SubscriptionId, again.SubscriptionId);
        Assert.AreEqual("active", again.State);
    }

    [TestMethod]
    public async Task Unknown_plan_is_rejected_before_any_write()
    {
        var (svc, maxio) = Create();
        var ex = await ExpectFailure(svc.SubscribeAsync(Alice, "not-offered", default));
        Assert.AreEqual(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.AreEqual(0, maxio.Writes);
    }

    [TestMethod]
    public async Task Another_users_subscription_is_not_found_and_untouched()
    {
        var (svc, maxio) = Create();
        var sub = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        var bob = new Subscriber("user-bob", "bob@example.com", "bob");   // fake has no customer for him -> 404
        maxio.Calls.Clear();
        var ex = await ExpectFailure(svc.CancelAsync(bob, sub.SubscriptionId, default));
        Assert.AreEqual(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.AreEqual(0, maxio.Writes);
    }

    // ------------------------------------------------------------------ provider failure drills

    [DataTestMethod]
    [DataRow(Fault.Http503)]
    [DataRow(Fault.Drop)]
    public async Task Failing_writes_send_exactly_one_request_and_give_a_clean_5xx(Fault fault)
    {
        // subscribe (first needs a customer: that write fails first)
        var (svc, maxio) = Create();
        maxio.WriteFault = fault;
        var ex = await ExpectFailure(svc.SubscribeAsync(Alice, "eshop-pro", default));
        Assert.IsTrue((int)ex.StatusCode >= 500, $"status {(int)ex.StatusCode}");
        Assert.AreEqual(1, maxio.Writes, "the SDK must not resend the write");
        Assert.IsFalse(ex.Message.Contains("MaxioAdvancedBilling"));

        // switch + cancel against an existing subscription
        var (svc2, maxio2) = Create();
        var sub = await svc2.SubscribeAsync(Alice, "eshop-pro", default);
        maxio2.WriteFault = fault;
        maxio2.Calls.Clear();
        var sw = await ExpectFailure(svc2.SwitchAsync(Alice, sub.SubscriptionId, "basic-plan", default));
        Assert.IsTrue((int)sw.StatusCode >= 500);
        Assert.AreEqual(1, maxio2.Writes);
        maxio2.Calls.Clear();
        var ca = await ExpectFailure(svc2.CancelAsync(Alice, sub.SubscriptionId, default));
        Assert.IsTrue((int)ca.StatusCode >= 500);
        Assert.AreEqual(1, maxio2.Writes);
    }

    [TestMethod]
    public async Task Write_that_landed_but_whose_answer_was_lost_is_reported_as_success()
    {
        foreach (var lost in new[] { Fault.Drop, Fault.Http500 })
        {
            var (svc, maxio) = Create();
            maxio.WriteFaultAfterLanding = Fault.None;
            var sub = await svc.SubscribeAsync(Alice, "eshop-pro", default);

            maxio.WriteFaultAfterLanding = lost;
            var switched = await svc.SwitchAsync(Alice, sub.SubscriptionId, "basic-plan", default);
            Assert.AreEqual("basic-plan", switched.PlanHandle);
            Assert.AreEqual(1, maxio.Posts("/migrations.json"));

            var cancelled = await svc.CancelAsync(Alice, sub.SubscriptionId, default);
            Assert.AreEqual("canceled", cancelled.State);
            Assert.AreEqual(1, maxio.Calls.Count(c => c.StartsWith("DELETE")));

            var (svc3, maxio3) = Create();
            maxio3.WriteFaultAfterLanding = lost;   // customer write lands, answer lost; subscription write too
            var created = await svc3.SubscribeAsync(Alice, "eshop-pro", default);
            Assert.AreEqual("active", created.State);
            Assert.AreEqual(1, maxio3.Posts("/subscriptions.json"));
            Assert.AreEqual(1, maxio3.Posts("/customers.json"));
        }
    }

    [TestMethod]
    public async Task Read_answered_503_once_then_200_succeeds()
    {
        var (svc, maxio) = Create();
        maxio.ReadFailuresBeforeSuccess = 1;
        var plans = await svc.ListPlansAsync(default);
        Assert.AreEqual(2, plans.Count);

        var sub = await svc.SubscribeAsync(Alice, "eshop-pro", default);
        maxio.ReadFailuresBeforeSuccess = 1;
        var mine = await svc.ListMineAsync(Alice, default);
        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual(sub.SubscriptionId, mine[0].SubscriptionId);
    }

    [TestMethod]
    public async Task Last_provider_call_failing_gives_no_success()
    {
        var (svc, maxio) = Create();
        maxio.FailPathFragment = "/subscriptions.json";   // customer is created, then the subscription write (and the settling read) 500
        var ex = await ExpectFailure(svc.SubscribeAsync(Alice, "eshop-pro", default));
        Assert.IsTrue((int)ex.StatusCode >= 500);
        Assert.AreEqual(0, maxio.Subs.Count);
    }
}
