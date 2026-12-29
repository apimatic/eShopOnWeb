using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    /// <summary>A tiny in-memory Maxio: plans, one customer by reference, subscriptions.</summary>
    private sealed class FakeMaxio : HttpMessageHandler
    {
        public int CustomerCreates, SubscriptionCreates, Migrations, Cancels;
        private readonly object _gate = new();
        private bool _customer;
        private readonly List<(int Id, string Handle, string State)> _subs = new();

        private static HttpResponseMessage Json(HttpStatusCode s, string body) =>
            new(s) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

        private string SubJson(int i)
        {
            var s = _subs[i];
            return "{\"subscription\":{\"id\":" + s.Id + ",\"state\":\"" + s.State + "\",\"product_price_in_cents\":2900,\"customer\":{\"id\":7,\"reference\":\"eshop-user:a@b.c\"},\"product\":{\"handle\":\"" + s.Handle + "\",\"name\":\"" + s.Handle + "\"}}}";
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            lock (_gate)
            {
                var path = req.RequestUri!.AbsolutePath;
                var body = req.Content?.ReadAsStringAsync().Result ?? "";
                if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
                    return Task.FromResult(Json(HttpStatusCode.OK,
                        """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900}},{"product":{"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]"""));
                if (path.EndsWith("/customers/lookup.json"))
                    return Task.FromResult(_customer
                        ? Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"eshop-user:a@b.c"}}""")
                        : Json(HttpStatusCode.NotFound, "{}"));
                if (req.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
                {
                    CustomerCreates++; _customer = true;
                    return Task.FromResult(Json(HttpStatusCode.Created, """{"customer":{"id":7,"reference":"eshop-user:a@b.c"}}"""));
                }
                if (path.EndsWith("/customers/7/subscriptions.json"))
                    return Task.FromResult(Json(HttpStatusCode.OK,
                        "[" + string.Join(",", Enumerable.Range(0, _subs.Count).Select(SubJson)) + "]"));
                if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
                {
                    SubscriptionCreates++;
                    _subs.Add((100 + _subs.Count, "eshop-pro", "active"));
                    return Task.FromResult(Json(HttpStatusCode.Created, SubJson(_subs.Count - 1)));
                }
                if (path.Contains("/migrations.json"))
                {
                    Migrations++;
                    _subs[0] = (_subs[0].Id, "basic-plan", "active");
                    return Task.FromResult(Json(HttpStatusCode.OK, SubJson(0)));
                }
                if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/"))
                {
                    Cancels++;
                    _subs[0] = (_subs[0].Id, _subs[0].Handle, "canceled");
                    return Task.FromResult(Json(HttpStatusCode.OK, SubJson(0)));
                }
                if (req.Method == HttpMethod.Get && path.Contains("/subscriptions/"))
                    return Task.FromResult(_subs.Count > 0 ? Json(HttpStatusCode.OK, SubJson(0)) : Json(HttpStatusCode.NotFound, "{}"));
                return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
            }
        }
    }

    private static (SubscriptionService Service, FakeMaxio Maxio) Build()
    {
        var maxio = new FakeMaxio();
        var client = new MaxioAdvancedBillingClient(new HttpClient(maxio) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new SubscriptionService(client, new Converge(), settings, NullLogger<SubscriptionService>.Instance), maxio);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        var (svc, maxio) = Build();
        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => svc.SubscribeAsync("A@b.c", "eshop-pro", CancellationToken.None)));

        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
        Assert.IsTrue(results.All(r => r.SubscriptionId == results[0].SubscriptionId && r.State == "active"));
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyWrite()
    {
        var (svc, maxio) = Build();
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => svc.SubscribeAsync("a@b.c", "nope", CancellationToken.None));
        Assert.AreEqual(SubscriptionFailure.BadRequest, ex.Kind);
        Assert.AreEqual(0, maxio.CustomerCreates + maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SwitchAndCancelAreRepeatSafe()
    {
        var (svc, maxio) = Build();
        var sub = await svc.SubscribeAsync("a@b.c", "eshop-pro", CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => svc.SwitchAsync("a@b.c", sub.SubscriptionId, "basic-plan", CancellationToken.None)));
        Assert.AreEqual(1, maxio.Migrations);

        var cancelled = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => svc.CancelAsync("a@b.c", sub.SubscriptionId, CancellationToken.None)));
        Assert.AreEqual(1, maxio.Cancels);
        Assert.IsTrue(cancelled.All(c => c.State == "canceled"));
    }

    [TestMethod]
    public async Task AnotherUsersSubscriptionIsNotFound()
    {
        var (svc, _) = Build();
        var sub = await svc.SubscribeAsync("a@b.c", "eshop-pro", CancellationToken.None);
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => svc.CancelAsync("other@b.c", sub.SubscriptionId, CancellationToken.None));
        Assert.AreEqual(SubscriptionFailure.NotFound, ex.Kind);
    }
}
