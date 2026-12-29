using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

/// <summary>Records every request that reaches the (stubbed) Maxio transport.</summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Requests)
        {
            Requests.Add(request);
            Bodies.Add(request.Content?.ReadAsStringAsync(ct).Result);
        }
        var response = _responder(request);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public int Count(HttpMethod method, string pathPart) =>
        Requests.Count(r => r.Method == method && r.RequestUri!.AbsolutePath.Contains(pathPart));
}

[TestClass]
public class SubscriptionServiceTests
{
    private const string Family = "test-family";
    private static readonly Shopper Alice = new("user-1", "alice.smith@example.com", "Alice", "Smith");

    private static readonly string Plans = Q(
        "[{'product':{'handle':'plan-pro','name':'Pro','price_in_cents':29900,'interval':1,'interval_unit':'month'}}," +
        "{'product':{'handle':'plan-basic','name':'Basic','price_in_cents':2900,'interval':1,'interval_unit':'month'}}]");

    private static readonly string Customer = Q("{'customer':{'id':7,'reference':'eshop-user:user-1'}}");

    private static string Q(string s) => s.Replace('\'', '"');

    private static string Sub(int id, string plan, string state) => Q(
        "{'subscription':{'id':" + id + ",'state':'" + state + "','product':{'handle':'" + plan + "','name':'" + plan +
        "','price_in_cents':100,'interval':1,'interval_unit':'month'},'customer':{'id':7}}}");

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static SubscriptionService NewService(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
        };
        options.Server.Production.Us.Site = "stub";
        options.Server.Production.Us.BaseUrl = "https://maxio.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = Family, PaymentCollectionMethod = "remittance" });
        return new SubscriptionService(client, settings, NullLogger<SubscriptionService>.Instance);
    }

    /// <summary>Maxio stand-in: a customer that exists, the plan list, and per-test overrides for everything else.</summary>
    private static StubHandler Maxio(
        Func<HttpRequestMessage, HttpResponseMessage?>? over = null,
        string subscriptions = "[]")
    {
        return new StubHandler(req =>
        {
            var overridden = over?.Invoke(req);
            if (overridden is not null) return overridden;
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, Customer);
            if (path.Contains("products.json")) return Json(HttpStatusCode.OK, Plans);
            if (req.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json")) return Json(HttpStatusCode.OK, subscriptions);
            return Json(HttpStatusCode.InternalServerError, "{}");
        });
    }

    [TestMethod]
    public async Task Subscribe_creates_one_subscription_and_confirms_plan_state_price()
    {
        var handler = Maxio(req => req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? Json(HttpStatusCode.Created, Sub(10, "plan-pro", "active")) : null);

        var view = await NewService(handler).SubscribeAsync(Alice, "plan-pro", default);

        Assert.AreEqual(10, view.SubscriptionId);
        Assert.AreEqual("plan-pro", view.PlanHandle);
        Assert.AreEqual("active", view.State);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
        var body = handler.Bodies.Last(b => b is not null && b.Contains("product_handle"))!;
        StringAssert.Contains(body, "\"customer_id\":7");
        StringAssert.Contains(body, "plan-pro");
    }

    [TestMethod]
    public async Task Subscribe_repeat_when_already_subscribed_makes_no_write()
    {
        var handler = Maxio(subscriptions: "[" + Sub(10, "plan-pro", "active") + "]");

        var view = await NewService(handler).SubscribeAsync(Alice, "plan-pro", default);

        Assert.AreEqual(10, view.SubscriptionId);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_creates_the_customer_once_when_missing()
    {
        var handler = Maxio(req =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p.Contains("customers/lookup")) return Json(HttpStatusCode.NotFound, "{}");
            if (req.Method == HttpMethod.Post && p.EndsWith("/customers.json")) return Json(HttpStatusCode.Created, Customer);
            if (req.Method == HttpMethod.Post && p.EndsWith("/subscriptions.json")) return Json(HttpStatusCode.Created, Sub(11, "plan-pro", "active"));
            return null;
        });

        await NewService(handler).SubscribeAsync(Alice, "plan-pro", default);

        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/customers.json"));
        StringAssert.Contains(handler.Bodies.First(b => b is not null && b.Contains("first_name"))!, "eshop-user:user-1");
    }

    [TestMethod]
    public async Task Subscribe_unknown_plan_is_400_and_writes_nothing()
    {
        var handler = Maxio();
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SubscribeAsync(Alice, "not-ours", default));
        Assert.AreEqual(HttpStatusCode.BadRequest, ex.Status);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Fault_write_answered_503_is_sent_once_and_caller_gets_a_clean_5xx()
    {
        var handler = Maxio(req => req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? Json(HttpStatusCode.ServiceUnavailable, "{}") : null);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SubscribeAsync(Alice, "plan-pro", default));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.Status);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Fault_write_connection_dropped_is_sent_once_and_caller_gets_a_clean_5xx()
    {
        var handler = Maxio(req => req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? throw new HttpRequestException("connection reset") : null);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SubscribeAsync(Alice, "plan-pro", default));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.Status);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Dropped_write_that_actually_landed_is_reported_as_success()
    {
        var listCalls = 0;
        var handler = Maxio(req =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && p.EndsWith("/subscriptions.json")) throw new HttpRequestException("reset after send");
            // first list (settle-before-write) is empty; the one after the drop shows the subscription
            if (req.Method == HttpMethod.Get && p.EndsWith("/subscriptions.json"))
                return Json(HttpStatusCode.OK, Interlocked.Increment(ref listCalls) == 1 ? "[]" : "[" + Sub(12, "plan-pro", "active") + "]");
            return null;
        });

        var view = await NewService(handler).SubscribeAsync(Alice, "plan-pro", default);

        Assert.AreEqual(12, view.SubscriptionId);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task Fault_read_503_once_then_200_succeeds()
    {
        var failed = 0;
        var handler = Maxio(req =>
            req.RequestUri!.AbsolutePath.Contains("products.json") && Interlocked.Increment(ref failed) == 1
                ? Json(HttpStatusCode.ServiceUnavailable, "{}") : null);

        var result = await NewService(handler).ListPlansAsync(default);

        Assert.AreEqual(2, result.Plans.Count);
        Assert.IsFalse(result.IsTruncated);
        Assert.AreEqual(2, handler.Count(HttpMethod.Get, "products.json"));
    }

    [TestMethod]
    public async Task Switch_unowned_subscription_is_404_and_migrates_nothing()
    {
        var handler = Maxio(subscriptions: "[" + Sub(10, "plan-pro", "active") + "]");
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SwitchAsync(Alice, 999, "plan-basic", default));
        Assert.AreEqual(HttpStatusCode.NotFound, ex.Status);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Switch_moves_the_subscription_to_the_new_plan()
    {
        var handler = Maxio(req => req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("migrations")
            ? Json(HttpStatusCode.OK, Sub(10, "plan-basic", "active")) : null,
            subscriptions: "[" + Sub(10, "plan-pro", "active") + "]");

        var view = await NewService(handler).SwitchAsync(Alice, 10, "plan-basic", default);

        Assert.AreEqual("plan-basic", view.PlanHandle);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "migrations"));
        StringAssert.Contains(handler.Bodies.Last(b => b is not null)!, "plan-basic");
    }

    [TestMethod]
    public async Task Fault_switch_migration_answered_500_gives_no_success()
    {
        var handler = Maxio(req => req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("migrations")
            ? Json(HttpStatusCode.InternalServerError, "{}") : null,
            subscriptions: "[" + Sub(10, "plan-pro", "active") + "]");

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).SwitchAsync(Alice, 10, "plan-basic", default));

        Assert.IsTrue((int)ex.Status >= 500);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "migrations"));
    }

    [TestMethod]
    public async Task Cancel_already_canceled_makes_no_write()
    {
        var handler = Maxio(subscriptions: "[" + Sub(10, "plan-pro", "canceled") + "]");
        var view = await NewService(handler).CancelAsync(Alice, 10, default);
        Assert.AreEqual("canceled", view.State);
        Assert.AreEqual(0, handler.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task Cancel_cancels_once_and_never_retries_the_delete()
    {
        var handler = Maxio(req => req.Method == HttpMethod.Delete ? Json(HttpStatusCode.ServiceUnavailable, "{}") : null,
            subscriptions: "[" + Sub(10, "plan-pro", "active") + "]");

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => NewService(handler).CancelAsync(Alice, 10, default));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.Status);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task Cancel_succeeds_and_reports_canceled_state()
    {
        var handler = Maxio(req => req.Method == HttpMethod.Delete ? Json(HttpStatusCode.OK, Sub(10, "plan-pro", "canceled")) : null,
            subscriptions: "[" + Sub(10, "plan-pro", "active") + "]");
        var view = await NewService(handler).CancelAsync(Alice, 10, default);
        Assert.AreEqual("canceled", view.State);
    }

    [TestMethod]
    public void Settings_validation_names_missing_keys_but_never_values()
    {
        var problems = MaxioSettings.Validate(new MaxioSettings { ApiKey = " ", Subdomain = "x", BaseUrl = "not a url" });
        Assert.IsTrue(problems.Any(p => p.Contains("Maxio:ApiKey")));
        Assert.IsTrue(problems.Any(p => p.Contains("Maxio:ProductFamilyHandle")));
        Assert.IsTrue(problems.Any(p => p.Contains("Maxio:BaseUrl")));
        Assert.AreEqual(0, MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }).Count);
    }
}
