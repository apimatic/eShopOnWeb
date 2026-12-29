using System;
using System.Collections.Generic;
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

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls.Add($"{r.Method} {r.RequestUri!.AbsolutePath}");
            return Task.FromResult(_responder(r));
        }
    }

    private const string ProductsJson = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
    private static string SubJson(string state, string handle) =>
        """{"subscription":{"id":42,"state":"STATE","customer":{"id":7,"reference":"u@x.com"},"product":{"id":1,"handle":"HANDLE","name":"P","price_in_cents":100}}}""".Replace("STATE", state).Replace("HANDLE", handle);

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static MaxioSubscriptionService Service(Stub stub)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        var options = Options.Create(new MaxioOptions { ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, options, new Turns(), NullLogger<MaxioSubscriptionService>.Instance);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsExistingLiveSubscription_WithoutWriting()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => Json(HttpStatusCode.OK, ProductsJson),
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"u@x.com"}}"""),
            var p when p.Contains("customers/7/subscriptions") => Json(HttpStatusCode.OK, "[" + SubJson("active", "eshop-pro") + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });

        var result = await Service(stub).SubscribeAsync("U@x.com", "eshop-pro", CancellationToken.None);

        Assert.IsFalse(result.Created);
        Assert.AreEqual(42, result.Subscription.Id);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public async Task Subscribe_RejectsPlanOutsideTheOfferedList()
    {
        var stub = new Stub(_ => Json(HttpStatusCode.OK, ProductsJson));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            Service(stub).SubscribeAsync("u@x.com", "not-offered", CancellationToken.None));
        Assert.AreEqual(400, ex.Status);
        Assert.AreEqual(1, stub.Calls.Count);   // only the plan list was read
    }

    [TestMethod]
    public async Task Cancel_WriteIsSentOnce_AndServerErrorIsNotRetried()
    {
        var stub = new Stub(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("customers/lookup")) return Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"u@x.com"}}""");
            if (r.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, SubJson("active", "eshop-pro"));
            return Json(HttpStatusCode.InternalServerError, "{}");   // the DELETE
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            Service(stub).CancelAsync("u@x.com", 42, CancellationToken.None));

        Assert.AreEqual(502, ex.Status);
        Assert.AreEqual(1, stub.Calls.FindAll(c => c.StartsWith("DELETE")).Count);
    }

    [TestMethod]
    public async Task Switch_OtherUsersSubscription_IsNotFound()
    {
        var stub = new Stub(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (p.Contains("product_families")) return Json(HttpStatusCode.OK, ProductsJson);
            if (p.Contains("customers/lookup")) return Json(HttpStatusCode.OK, """{"customer":{"id":99,"reference":"u@x.com"}}""");
            return Json(HttpStatusCode.OK, SubJson("active", "basic-plan"));   // belongs to customer 7
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() =>
            Service(stub).SwitchAsync("u@x.com", 42, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(404, ex.Status);
        Assert.IsFalse(stub.Calls.Exists(c => c.StartsWith("POST")));
    }

    [TestMethod]
    public void Options_ReportMissingKeysByNameOnly()
    {
        var problems = new MaxioOptions().Validate();
        Assert.IsTrue(problems.Length >= 3);
        Assert.IsTrue(Array.Exists(problems, p => p.StartsWith("Maxio:ApiKey")));
        Assert.AreEqual(0, new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }.Validate().Length);
    }
}
