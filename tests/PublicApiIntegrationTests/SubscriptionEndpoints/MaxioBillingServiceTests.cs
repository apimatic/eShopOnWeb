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
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioBillingServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Calls { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (Calls) Calls.Add((r.Method, r.RequestUri!.AbsolutePath));
            var resp = Responder(r);
            resp.RequestMessage = r;
            return Task.FromResult(resp);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode s, string json) =>
        new(s) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string Products = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"u1"}}""";
    private const string LiveSub = """{"subscription":{"id":5,"state":"active","customer":{"id":7},"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900}}}""";

    private static (MaxioBillingService Svc, Stub Stub) Build()
    {
        var stub = new Stub();
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
                Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(1), MaxJitter = TimeSpan.Zero },
            });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new MaxioBillingService(client, settings, new Turns(), NullLogger<MaxioBillingService>.Instance), stub);
    }

    private static readonly SubscriberIdentity User = new("u1", "u1@example.com");

    [TestMethod]
    public async Task Subscribe_Repeat_ReturnsExistingWithoutWriting()
    {
        var (svc, stub) = Build();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => Json(HttpStatusCode.OK, Products),
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/customers/7/subscriptions.json") => Json(HttpStatusCode.OK, "[" + LiveSub + "]"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

        var result = await svc.SubscribeAsync(User, "eshop-pro", default);

        Assert.IsFalse(result.Created);
        Assert.AreEqual(5, result.Subscription.Id);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_UnofferedPlan_Is422AndNothingIsWritten()
    {
        var (svc, stub) = Build();
        stub.Responder = _ => Json(HttpStatusCode.OK, Products);

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.SubscribeAsync(User, "other", default));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_WriteIsSentOnce_EvenWhenMaxioAnswers503()
    {
        var (svc, stub) = Build();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => Json(HttpStatusCode.OK, Products),
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/customers/7/subscriptions.json") => Json(HttpStatusCode.OK, "[]"),
            var p when p.EndsWith("/subscriptions.json") && r.Method == HttpMethod.Post => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.SubscribeAsync(User, "eshop-pro", default));

        Assert.AreEqual(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.AreEqual(1, stub.Calls.Count(c => c.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Cancel_OfAnotherUsersSubscription_Is404()
    {
        var (svc, stub) = Build();
        stub.Responder = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.EndsWith("/subscriptions/5.json") => Json(HttpStatusCode.OK, LiveSub.Replace("\"customer\":{\"id\":7}", "\"customer\":{\"id\":99}")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.CancelAsync(User, 5, default));

        Assert.AreEqual(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.IsFalse(stub.Calls.Any(c => c.Method == HttpMethod.Post || c.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public void Settings_Validator_RejectsMissingKeyAndAcceptsBaseUrlWithoutSubdomain()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ProductFamilyHandle = "f", Subdomain = "s" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "nope" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "http://h" }).Succeeded);
    }
}
