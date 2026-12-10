using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApiIntegrationTests.Payments;

/// <summary>Exercises the real SDK client against a stubbed HttpClient (no network).</summary>
[TestClass]
public class PayPalGatewayTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path, string? Body, string? RequestId)> Calls { get; } = new();

        public Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.TryGetValues("PayPal-Request-Id", out var ids);
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content?.ReadAsStringAsync().Result, ids?.FirstOrDefault()));
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static PayPalGateway Gateway(Stub stub) =>
        new(new PayPalServerSdkClient(new HttpClient(stub), new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" },
        }), new PayPalSettings { Currency = "USD" }, NullLogger<PayPalGateway>.Instance);

    private static HttpResponseMessage Token() => Json(HttpStatusCode.OK, """{"access_token":"t","token_type":"Bearer","expires_in":3600}""");

    [TestMethod]
    public async Task CreateOrder_SendsExactAmountAndCurrency_AndReturnsOrderId()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.EndsWith("/token") ? Token() : Json(HttpStatusCode.Created, """{"id":"ORD1","status":"CREATED"}"""));
        var id = await Gateway(stub).CreateOrderAsync("co-1", "ESHOP-1", "1", 50.29m, default);
        Assert.AreEqual("ORD1", id);
        var post = stub.Calls.Single(c => c.Path == "/v2/checkout/orders");
        StringAssert.Contains(post.Body!, "\"intent\":\"AUTHORIZE\"");
        StringAssert.Contains(post.Body!, "\"value\":\"50.29\"");
        StringAssert.Contains(post.Body!, "\"currency_code\":\"USD\"");
        Assert.AreEqual("co-1", post.RequestId);
    }

    [TestMethod]
    public async Task Write_WhoseConnectionFails_IsReplayedOnceWithTheSameRequestId_ThenReportedAsUnknown()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.EndsWith("/token") ? Token() : throw new HttpRequestException("connection reset"));
        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() => Gateway(stub).CaptureAsync("cap-9", "AUTH9", 10m, default));
        Assert.IsTrue(ex.OutcomeUnknown);
        var captures = stub.Calls.Where(c => c.Path.EndsWith("/capture")).ToList();
        Assert.AreEqual(2, captures.Count);
        Assert.IsTrue(captures.All(c => c.RequestId == "cap-9"));
    }

    [TestMethod]
    public async Task Write_Answered500_IsReplayedOnce_AndFlaggedAsServerError()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.EndsWith("/token") ? Token()
            : Json(HttpStatusCode.InternalServerError, """{"name":"INTERNAL_SERVER_ERROR","message":"boom","debug_id":"d1"}"""));
        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() => Gateway(stub).VoidAsync("void-1", "AUTH1", default));
        Assert.IsTrue(ex.ServerError);
        Assert.AreEqual(2, stub.Calls.Count(c => c.Path.EndsWith("/void")));
    }

    [TestMethod]
    public async Task Rejection_CarriesPayPalsReasonAndIsNotUnknown()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.EndsWith("/token") ? Token()
            : Json(HttpStatusCode.UnprocessableEntity, """{"name":"UNPROCESSABLE_ENTITY","message":"business validation failed","debug_id":"d2","details":[{"issue":"INSTRUMENT_DECLINED"}]}"""));
        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() => Gateway(stub).AuthorizeAsync("au-1", "ORD1", new CardInput { Name = "T", Number = "4111111111111111", Expiry = "2030-12", SecurityCode = "123" }, null, default));
        Assert.IsFalse(ex.OutcomeUnknown);
        StringAssert.Contains(ex.Message, "INSTRUMENT_DECLINED");
        Assert.IsFalse(ex.Message.Contains("4111"));
        Assert.AreEqual(1, stub.Calls.Count(c => c.Path.EndsWith("/authorize")));
    }
}
