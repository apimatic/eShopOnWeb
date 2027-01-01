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
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class FakeMaxio : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        public string SubscriptionOwnerId = "7";
        public string SubscriptionState = "active";
        public bool CustomerExists = true;
        private int _created;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add($"{req.Method} {path}");
            await Task.Delay(50, ct); // let overlapping callers overlap
            if (req.Method == HttpMethod.Get && path.Contains("/products.json"))
                return Json("[{\"product\":{\"id\":1,\"handle\":\"eshop-pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}},"
                          + "{\"product\":{\"id\":2,\"handle\":\"basic-plan\",\"name\":\"Basic\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (req.Method == HttpMethod.Get && path.Contains("/customers/lookup"))
                return CustomerExists ? Json("{\"customer\":{\"id\":7,\"reference\":\"u\"}}") : Json("{}", HttpStatusCode.NotFound);
            if (req.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            { CustomerExists = true; return Json("{\"customer\":{\"id\":7}}", HttpStatusCode.Created); }
            if (req.Method == HttpMethod.Get && path.Contains("/customers/7/subscriptions"))
                return Json(_created > 0 ? "[" + Sub(100) + "]" : "[]");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            { Interlocked.Increment(ref _created); return Json(Sub(100), HttpStatusCode.Created); }
            if (req.Method == HttpMethod.Get && path.Contains("/subscriptions/100.json"))
                return Json(Sub(100));
            if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/100.json"))
                return Json(Sub(100, "canceled"));
            return Json("{}", HttpStatusCode.NotFound);
        }

        private string Sub(int id, string? state = null) =>
            "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + (state ?? SubscriptionState) + "\",\"product_price_in_cents\":29900,"
            + "\"customer\":{\"id\":" + SubscriptionOwnerId + "},\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro\"}}}";

        private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class Contacts : ISubscriberContacts
    {
        public Task<string?> GetEmailAsync(string userName, CancellationToken ct) => Task.FromResult<string?>("u@example.com");
    }

    private static (SubscriptionService Service, FakeMaxio Maxio) Build()
    {
        var maxio = new FakeMaxio();
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(maxio) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" });
        return (new SubscriptionService(client, new InFlight(), new Contacts(), settings, NullLogger<SubscriptionService>.Instance), maxio);
    }

    [TestMethod]
    public async Task DoubleSubscribe_CreatesOneSubscription()
    {
        var (service, maxio) = Build();
        maxio.CustomerExists = false;

        var results = await Task.WhenAll(service.SubscribeAsync("u", "eshop-pro"), service.SubscribeAsync("u", "eshop-pro"));

        Assert.IsTrue(results.All(r => r.PlanHandle == "eshop-pro" && r.Id == 100));
        Assert.AreEqual(1, maxio.Calls.Count(c => c == "POST /subscriptions.json"));
        Assert.AreEqual(1, maxio.Calls.Count(c => c == "POST /customers.json"));
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_Is422_AndWritesNothing()
    {
        var (service, maxio) = Build();
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => service.SubscribeAsync("u", "not-offered"));
        Assert.AreEqual(422, ex.StatusCode);
        Assert.IsFalse(maxio.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Cancel_AnotherUsersSubscription_Is404_AndWritesNothing()
    {
        var (service, maxio) = Build();
        maxio.SubscriptionOwnerId = "999";
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => service.CancelAsync("u", 100));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(maxio.Calls.Any(c => c.StartsWith("DELETE")));
    }

    [TestMethod]
    public async Task Cancel_AlreadyCanceled_IsAnsweredWithoutWrite()
    {
        var (service, maxio) = Build();
        maxio.SubscriptionState = "canceled";
        var view = await service.CancelAsync("u", 100);
        Assert.AreEqual("canceled", view.State);
        Assert.IsFalse(maxio.Calls.Any(c => c.StartsWith("DELETE")));
    }

    [TestMethod]
    public async Task Cancel_Active_SendsOneDelete()
    {
        var (service, maxio) = Build();
        var view = await service.CancelAsync("u", 100);
        Assert.AreEqual("canceled", view.State);
        Assert.AreEqual(1, maxio.Calls.Count(c => c.StartsWith("DELETE")));
    }

    [TestMethod]
    public void Settings_MissingValues_AreRejected()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { BaseUrl = "not a url" });
        Assert.IsTrue(result.Failed);
        Assert.AreEqual(4, result.Failures!.Count());
    }
}
