using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Failure paths that cannot be provoked on demand in the sandbox (a dropped connection, an unreadable answer,
/// an expired token) are exercised through the HttpClient seam of the SDK. Success paths run against the sandbox
/// in <see cref="StudioEndpointsTest"/>.
/// </summary>
[TestClass]
public class MindbodyGatewayTest
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Paths { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static readonly string TokenJson = $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"t\",\"Expires\":\"{DateTimeOffset.UtcNow.AddHours(24):O}\"}}";

    private static MindbodyGateway Gateway(StubHandler handler) =>
        new(new MindbodyPublicApiClient(new HttpClient(handler),
                new MindbodyPublicApiClientOptions { ApiKey = "test-key", Retry = MindbodyPublicApi.Core.Configuration.RetryOptions.Disabled() }),
            new MindbodySettings { ApiKey = "test-key", SiteId = "1", Username = "u", Password = "p" },
            NullLogger<MindbodyGateway>.Instance);

    private static Task<string> CancelCall(MindbodyGateway g, bool okWhenUnreadable) =>
        g.Call(async (tok, ct) =>
        {
            var r = await g.Client.ClassApi.RemoveClientFromClass(new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
            {
                SiteId = g.SiteId, Authorization = tok,
                Body = new MindbodyPublicApi.Models.RemoveClientFromClassRequest { ClassId = 1, ClientId = "1" },
            }, cancellationToken: ct);
            return "done";
        }, CancellationToken.None, write: true, successWhenUnreadable: okWhenUnreadable);

    [TestMethod]
    public async Task ADroppedConnectionOnAWriteIsAnUnknownOutcomeAndIsNeverResent()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson)
            : throw new HttpRequestException("connection reset"));
        var g = Gateway(handler);

        await Assert.ThrowsExceptionAsync<StudioUnknownOutcomeException>(() => CancelCall(g, false));
        Assert.AreEqual(1, handler.Paths.FindAll(p => p.StartsWith("POST") && p.Contains("removeclientfromclass")).Count);
    }

    [TestMethod]
    public async Task AnUnreadableAnswerToAWriteIsUnknownUnlessTheAnswerIsNotNeeded()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson)
            : Json(HttpStatusCode.OK, "{\"Class\":{\"Clients\":[{\"LastModifiedDateTime\":\"not a date\"}]}}"));
        var g = Gateway(handler);

        await Assert.ThrowsExceptionAsync<StudioUnknownOutcomeException>(() => CancelCall(g, false));
        // a 2xx is the studio saying it did it; with nothing to read from the answer that is a success
        Assert.IsNull(await CancelCall(g, true)); // no exception: accepted
    }

    [TestMethod]
    public async Task AnExpiredTokenIsReissuedOnceAndTheCallIsSentAgain()
    {
        var calls = 0;
        var handler = new StubHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")) return Json(HttpStatusCode.OK, TokenJson);
            return ++calls == 1
                ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}")
                : Json(HttpStatusCode.OK, "{\"Class\":{}}");
        });
        var g = Gateway(handler);

        Assert.AreEqual("done", await CancelCall(g, false));
        Assert.AreEqual(2, handler.Paths.FindAll(p => p.Contains("usertoken")).Count);
    }

    [TestMethod]
    public async Task AStudioRefusalIsA4xxWithTheStudiosReasonAndAnOutageIsNot()
    {
        var refusal = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson)
            : Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"ClassFull\"}}"));
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => CancelCall(Gateway(refusal), false));
        Assert.AreEqual(422, ex.StatusCode);
        Assert.AreEqual("Class is full", ex.Message);

        var outage = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson)
            : Json(HttpStatusCode.InternalServerError, "{}"));
        var down = await Assert.ThrowsExceptionAsync<StudioException>(() => CancelCall(Gateway(outage), false));
        Assert.AreEqual(502, down.StatusCode);
    }

    [TestMethod]
    public void MissingCredentialsStopTheAppFromStartingAndNameTheKey()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = "k", ["Mindbody:SiteId"] = "1", ["Mindbody:Username"] = "u", ["Mindbody:Password"] = "  ",
            }).Build();
        var ex = Assert.ThrowsException<InvalidOperationException>(() => MindbodySettings.Load(config));
        StringAssert.Contains(ex.Message, "Mindbody:Password");
    }
}
