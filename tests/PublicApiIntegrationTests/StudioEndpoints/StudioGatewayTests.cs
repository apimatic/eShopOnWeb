using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Requests.SiteApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The failure paths (connection loss, rejected or expired staff token, refusals) cannot be provoked on demand
/// in the sandbox, so these tests drive the SDK client over a transport that fails on cue. Nothing here stands in
/// for a Mindbody answer to a feature: the feature behaviour is covered against the sandbox in StudioSandboxTests.
/// </summary>
[TestClass]
public class StudioGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public int Issued;
        public int Calls;
        public Func<int, HttpResponseMessage>? Respond;
        public bool BreakConnection;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref Issued);
                var expires = DateTimeOffset.UtcNow.AddHours(24).ToString("o");
                return Task.FromResult(Json(HttpStatusCode.OK, $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"token-{n}\",\"Expires\":\"{expires}\"}}"));
            }
            var call = Interlocked.Increment(ref Calls);
            if (BreakConnection) throw new HttpRequestException("connection reset");
            return Task.FromResult(Respond!(call));
        }

        public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (StudioGateway Gateway, StubHandler Handler, TestClock Clock, MindbodyPublicApiClient Client) Build()
    {
        var handler = new StubHandler();
        var clock = new TestClock();
        var client = new MindbodyPublicApiClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MindbodyPublicApiClientOptions { ApiKey = "test-key", Retry = RetryOptions.Disabled() });
        var settings = Options.Create(new MindbodySettings { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" });
        var tokens = new StaffTokenProvider(client, settings, clock);
        return (new StudioGateway(client, tokens, NullLogger<StudioGateway>.Instance), handler, clock, client);
    }

    private static Task<MindbodyPublicApi.Models.GetSitesResponse> Call(StudioGateway g, MindbodyPublicApiClient c, List<string> sent) =>
        g.CallAsync("GetSites", token =>
        {
            sent.Add(token);
            return c.SiteApi.GetSites(new GetSitesOperationRequest { Authorization = token });
        }, CancellationToken.None);

    [TestMethod]
    public async Task ConnectionLossOnAWriteIsReportedAsAnUnknownOutcome()
    {
        var (gateway, handler, _, client) = Build();
        handler.BreakConnection = true;

        var ex = await Assert.ThrowsExceptionAsync<StudioProviderException>(() => Call(gateway, client, new()));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public async Task RejectedStaffTokenIsReissuedOnceAndTheCallSentAgain()
    {
        var (gateway, handler, _, client) = Build();
        handler.Respond = call => call == 1
            ? StubHandler.Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}")
            : StubHandler.Json(HttpStatusCode.OK, "{\"Sites\":[]}");
        var sent = new List<string>();

        var result = await Call(gateway, client, sent);

        Assert.IsNotNull(result);
        Assert.AreEqual(2, handler.Issued);
        CollectionAssert.AreEqual(new[] { "token-1", "token-2" }, sent);
    }

    [TestMethod]
    public async Task ASecondRejectionReachesTheCallerAsAServiceProblemNotAShopperError()
    {
        var (gateway, handler, _, client) = Build();
        handler.Respond = _ => StubHandler.Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"no\",\"Code\":\"DeniedAccess\"}}");

        var ex = await Assert.ThrowsExceptionAsync<StudioProviderException>(() => Call(gateway, client, new()));

        Assert.AreEqual(2, handler.Issued);
        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public async Task StaffTokenIsReusedWhileValidAndReissuedAfterItsLifeEndsWithoutARestart()
    {
        var (gateway, handler, clock, client) = Build();
        handler.Respond = _ => StubHandler.Json(HttpStatusCode.OK, "{\"Sites\":[]}");
        var sent = new List<string>();

        await Call(gateway, client, sent);
        await Call(gateway, client, sent);
        Assert.AreEqual(1, handler.Issued, "a valid token is reused");

        clock.Now = clock.Now.AddDays(21); // weeks of uptime
        await Call(gateway, client, sent);
        Assert.AreEqual(2, handler.Issued, "an expired token is replaced");
        Assert.AreEqual("token-2", sent[^1]);
    }

    [TestMethod]
    public async Task StudioRefusalOfTheRequestBecomesA4xxWithItsReason()
    {
        var (gateway, handler, _, client) = Build();
        handler.Respond = _ => StubHandler.Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"InvalidClassState\"}}");

        var ex = await Assert.ThrowsExceptionAsync<StudioProviderException>(() => Call(gateway, client, new()));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.AreEqual("Class is full", ex.Message);
        Assert.IsFalse(ex.OutcomeUnknown);
    }

    [TestMethod]
    public async Task StudioServerErrorIsAnUnknownOutcomeAnd503()
    {
        var (gateway, handler, _, client) = Build();
        handler.Respond = _ => StubHandler.Json(HttpStatusCode.InternalServerError, "{\"Error\":{\"Message\":\"boom\",\"Code\":\"X\"}}");

        var ex = await Assert.ThrowsExceptionAsync<StudioProviderException>(() => Call(gateway, client, new()));

        Assert.AreEqual(503, ex.StatusCode);
        Assert.IsTrue(ex.OutcomeUnknown);
    }
}
