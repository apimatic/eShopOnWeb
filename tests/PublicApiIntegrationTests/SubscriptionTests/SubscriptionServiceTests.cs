using System;
using System.Collections.Concurrent;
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

namespace Microsoft.eShopWeb.PublicApiIntegrationTests.SubscriptionTests;

/// <summary>Fake Maxio: an in-memory customer + subscription list behind an HttpMessageHandler.</summary>
internal sealed class FakeMaxio : HttpMessageHandler
{
    public ConcurrentBag<string> Calls { get; } = new();
    private int _customerCreated;
    private int _subscriptionCreated;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        Calls.Add($"{request.Method} {path}");
        string Json(string s) => s;
        HttpResponseMessage Ok(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request };

        const string product = "{\"id\":1,\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"product_family\":{\"handle\":\"fam\"}}";
        const string customer = "{\"customer\":{\"id\":7,\"reference\":\"user-1\",\"email\":\"a@b.c\"}}";
        var sub = "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product_price_in_cents\":29900,\"product\":" + product + "}}";

        if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
            return Task.FromResult(Ok("[{\"product\":" + product + "}]"));
        if (path.EndsWith("/customers/lookup.json"))
            return Task.FromResult(Volatile.Read(ref _customerCreated) == 0
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}"), RequestMessage = request }
                : Ok(customer));
        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            Interlocked.Increment(ref _customerCreated);
            return Task.FromResult(Ok(customer, HttpStatusCode.Created));
        }
        if (path.EndsWith("/customers/7/subscriptions.json"))
            return Task.FromResult(Ok(Volatile.Read(ref _subscriptionCreated) == 0 ? "[]" : "[" + sub + "]"));
        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            Interlocked.Increment(ref _subscriptionCreated);
            return Task.FromResult(Ok(sub, HttpStatusCode.Created));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}"), RequestMessage = request });
    }
}

[TestClass]
public class SubscriptionServiceTests
{
    private static SubscriptionService Create(FakeMaxio fake)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake),
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new SubscriptionService(client, settings, NullLogger<SubscriptionService>.Instance);
    }

    [TestMethod]
    public async Task ConcurrentSubscribe_CreatesOneCustomerAndOneSubscription()
    {
        var fake = new FakeMaxio();
        var service = Create(fake);
        var user = new MaxioUser("user-1", "a@b.c", "A", "B");

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.SubscribeAsync(user, "pro", CancellationToken.None)));

        Assert.IsTrue(results.All(r => r.Subscription.Id == 42));
        Assert.AreEqual(1, results.Count(r => r.Created));
        Assert.AreEqual(1, fake.Calls.Count(c => c == "POST /customers.json"));
        Assert.AreEqual(1, fake.Calls.Count(c => c == "POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_IsRejectedWithoutAnyWrite()
    {
        var fake = new FakeMaxio();
        var service = Create(fake);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SubscribeAsync(new MaxioUser("user-1", "a@b.c", "A", "B"), "not-offered", CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.Status);
        Assert.IsFalse(fake.Calls.Any(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public void Settings_MissingValues_AreRejected()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://localhost:1" }).Succeeded);
    }
}
