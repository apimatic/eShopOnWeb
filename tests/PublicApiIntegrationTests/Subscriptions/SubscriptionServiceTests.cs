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

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var (status, json) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static SubscriptionService Build(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new SubscriptionService(client, settings, new Converge(), NullLogger<SubscriptionService>.Instance);
    }

    private const string PlansJson = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
    private const string CustomerJson = """{"customer":{"id":7,"reference":"eshop-user:me@x.com"}}""";
    private const string SubJson = """{"subscription":{"id":42,"state":"active","product":{"handle":"eshop-pro"},"customer":{"reference":"eshop-user:me@x.com"}}}""";

    [TestMethod]
    public async Task Subscribe_WhenSubscriptionAlreadyExists_DoesNotCreateAnother()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => (HttpStatusCode.OK, PlansJson),
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, CustomerJson),
            var p when p.EndsWith("subscriptions.json") && r.Method == HttpMethod.Get => (HttpStatusCode.OK, "[" + SubJson + "]"),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        });

        var result = await Build(handler).SubscribeAsync("Me@x.com", "me@x.com", "eshop-pro", default);

        Assert.AreEqual(42, result.Subscription.Id);
        Assert.IsFalse(result.Created);
        Assert.IsFalse(handler.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_Is400WithoutWrites()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, PlansJson));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(handler).SubscribeAsync("me@x.com", "me@x.com", "nope", default));
        Assert.AreEqual(400, ex.StatusCode);
        Assert.IsFalse(handler.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Cancel_SubscriptionOfAnotherCustomer_Is404()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, SubJson));
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(
            () => Build(handler).CancelAsync("someone-else@x.com", 42, default));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.IsFalse(handler.Requests.Any(r => r.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task Cancel_WriteRefusedButSubscriptionCanceled_ReturnsSuccess()
    {
        var reads = 0;
        var handler = new StubHandler(r =>
        {
            if (r.Method == HttpMethod.Delete) return (HttpStatusCode.UnprocessableEntity, """{"errors":["already canceled"]}""");
            reads++;
            // first read (ownership) active, later reads (converge find) canceled
            return (HttpStatusCode.OK, reads == 1 ? SubJson : SubJson.Replace("\"active\"", "\"canceled\""));
        });
        var result = await Build(handler).CancelAsync("me@x.com", 42, default);
        Assert.AreEqual("canceled", result.State);
    }

    [TestMethod]
    public void Settings_MissingApiKey_IsRejected()
    {
        Assert.IsNotNull(MaxioSettings.Validate(new MaxioSettings { Subdomain = "s", ProductFamilyHandle = "f" }));
        Assert.IsNull(MaxioSettings.Validate(new MaxioSettings { ApiKey = "k", BaseUrl = "https://x", ProductFamilyHandle = "f" }));
    }
}
