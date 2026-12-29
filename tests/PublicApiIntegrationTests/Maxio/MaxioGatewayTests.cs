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

namespace Microsoft.eShopWeb.PublicApiIntegrationTests.Maxio;

[TestClass]
public class MaxioGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpMethod> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.Method);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static MaxioGateway GatewayFor(StubHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        return new MaxioGateway(client,
            Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" }),
            NullLogger<MaxioGateway>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [TestMethod]
    public async Task Write_Answered_503_Is_Sent_Once_And_Reported_Unavailable()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.ServiceUnavailable, "{}"));
        var ex = await Assert.ThrowsExceptionAsync<MaxioException>(() => GatewayFor(handler).CancelSubscription(1));
        Assert.AreEqual(MaxioFailure.Unavailable, ex.Failure);
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task Write_Dropped_Connection_Is_Unknown_Outcome_And_Not_Resent()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("reset"));
        var ex = await Assert.ThrowsExceptionAsync<MaxioException>(() => GatewayFor(handler).MigrateSubscription(1, "p"));
        Assert.AreEqual(MaxioFailure.UnknownOutcome, ex.Failure);
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task Write_422_Is_Refused_With_Message()
    {
        var handler = new StubHandler(_ => Json((HttpStatusCode)422, "{\"errors\":[\"nope\"]}"));
        var ex = await Assert.ThrowsExceptionAsync<MaxioException>(() => GatewayFor(handler).CreateSubscription(1, "p"));
        Assert.AreEqual(MaxioFailure.Refused, ex.Failure);
        StringAssert.Contains(ex.Message, "nope");
    }

    [TestMethod]
    public async Task Read_404_Customer_Is_Null()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound, "{}"));
        Assert.IsNull(await GatewayFor(handler).FindCustomer("eshop:x", CancellationToken.None));
    }

    [TestMethod]
    public async Task Turns_Serialises_Same_Key()
    {
        var turns = new Turns();
        var running = 0;
        var max = 0;
        async Task<int> Work()
        {
            var n = Interlocked.Increment(ref running);
            max = Math.Max(max, n);
            await Task.Delay(30);
            Interlocked.Decrement(ref running);
            return 1;
        }
        await Task.WhenAll(turns.Take("k", Work, default), turns.Take("k", Work, default));
        Assert.AreEqual(1, max);
    }

    [TestMethod]
    public void Reference_Is_Stable_Per_User()
    {
        Assert.AreEqual("eshop:demo@x.com", SubscriptionService.ReferenceFor("  Demo@X.com "));
    }
}
