using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Error-mapping tests at the SDK's HttpClient seam. The test credential below is a placeholder, not a Maxio secret.
/// </summary>
[TestClass]
public class MaxioGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static (MaxioGateway Gateway, StubHandler Handler) Build(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var capture = new MaxioErrorCaptureHandler { InnerHandler = handler };
        var client = new MaxioAdvancedBillingClient(new HttpClient(capture), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-placeholder", Password = "x" },
            Retry = RetryOptions.Disabled(),
        });
        return (new MaxioGateway(client, NullLogger<MaxioGateway>.Instance), handler);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static Task<object> Read(MaxioGateway gw) =>
        gw.RunAsync<object>(async (c, t) => await c.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = 1 }, cancellationToken: t), CancellationToken.None);

    [TestMethod]
    public async Task A_422_reaches_the_caller_as_a_422_with_Maxios_reason()
    {
        var (gw, _) = Build(_ => Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Product is archived\"]}"));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Read(gw));
        Assert.AreEqual(422, ex.Status);
        StringAssert.Contains(ex.Message, "Product is archived");
    }

    [TestMethod]
    public async Task A_404_stays_a_404()
    {
        var (gw, _) = Build(_ => Json(HttpStatusCode.NotFound, "{}"));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Read(gw));
        Assert.AreEqual(404, ex.Status);
    }

    [TestMethod]
    public async Task Our_credential_failing_is_not_the_callers_fault()
    {
        var (gw, _) = Build(_ => Json(HttpStatusCode.Unauthorized, "{\"error\":\"bad key\"}"));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Read(gw));
        Assert.AreEqual(502, ex.Status);
        Assert.IsFalse(ex.Message.Contains("bad key"));
    }

    [TestMethod]
    public async Task A_connection_failure_is_an_unknown_outcome()
    {
        var (gw, handler) = Build(_ => throw new HttpRequestException("connection reset"));
        await Assert.ThrowsExceptionAsync<BillingUnknownOutcomeException>(() => Read(gw));
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task An_unreadable_error_body_keeps_the_status()
    {
        var (gw, _) = Build(_ => Json(HttpStatusCode.UnprocessableEntity, "<html>not json</html>"));
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Read(gw));
        Assert.AreEqual(422, ex.Status);
    }

    [TestMethod]
    public void Options_refuse_a_missing_key_and_name_it_without_echoing_values()
    {
        var msg = new MaxioOptions { ApiKey = " ", Environment = "us", Subdomain = "x" }.Validate();
        StringAssert.Contains(msg, "Maxio:ApiKey");
        Assert.IsNull(new MaxioOptions { ApiKey = "k", Environment = "us", BaseUrl = "https://example.test" }.Validate());
        StringAssert.Contains(new MaxioOptions { ApiKey = "k", Environment = "us" }.Validate(), "Maxio:Subdomain");
    }
}
