using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Models;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The gateway against a stubbed transport (the stub sits under the SDK, at the HttpClient): how each kind of
/// failure reaches the caller. These do not need the sandbox.
/// </summary>
[TestClass]
public class MindbodyGatewayTest
{
    private sealed class Monitor : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } = new()
        {
            ApiKey = "test-key", SiteId = "1", Username = "u", Password = "p", BaseUrl = "https://mindbody.test",
        };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<string> Paths { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(_respond(request));
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public Factory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TokenOrElse(HttpRequestMessage r, Func<HttpResponseMessage> other) =>
        r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, "{\"TokenType\":\"Bearer\",\"AccessToken\":\"tok\",\"Expires\":\"" + DateTime.UtcNow.AddHours(24).ToString("o") + "\"}")
            : other();

    private static MindbodyGateway NewGateway(StubHandler handler) =>
        new(new Factory(handler), new Monitor(), NullLoggerFactory.Instance, NullLogger<MindbodyGateway>.Instance);

    private static Task<AddClientToClassResponse> Book(MindbodyGateway gw, CancellationToken ct) =>
        gw.WriteAsync(ctx => gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = ctx.SiteId,
            Authorization = ctx.Token,
            Body = new AddClientToClassRequest { ClientId = "c", ClassId = 1 },
        }, ctx.Options, ct), ct);

    [TestMethod]
    public async Task AWriteThatLosesItsConnectionIsAnUnknownOutcomeNotAFailure()
    {
        var handler = new StubHandler(r => TokenOrElse(r, () => throw new HttpRequestException("connection reset")));
        var gw = NewGateway(handler);

        await Assert.ThrowsExceptionAsync<UnknownOutcomeException>(() => Book(gw, CancellationToken.None));
        // a write is never resent by the SDK: one attempt at the booking
        Assert.AreEqual(1, handler.Paths.FindAll(p => p.EndsWith("/class/addclienttoclass")).Count);
    }

    [TestMethod]
    public async Task AReadThatLosesItsConnectionIsA503()
    {
        var handler = new StubHandler(r => TokenOrElse(r, () => throw new HttpRequestException("connection reset")));
        var gw = NewGateway(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gw.ReadAsync(ctx =>
            gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest { SiteId = ctx.SiteId, Authorization = ctx.Token }, ctx.Options, CancellationToken.None),
            CancellationToken.None));
        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public async Task AWriteAnsweredWithAnUnreadableSuccessIsAnUnknownOutcome()
    {
        var handler = new StubHandler(r => TokenOrElse(r, () => Json(HttpStatusCode.OK, "{\"Visit\": 12}")));
        var gw = NewGateway(handler);

        await Assert.ThrowsExceptionAsync<UnknownOutcomeException>(() => Book(gw, CancellationToken.None));
    }

    [TestMethod]
    public async Task AProviderRefusalKeepsItsReasonAnd4xxStatus()
    {
        var handler = new StubHandler(r => TokenOrElse(r, () =>
            Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"The class is full.\",\"Code\":\"ValidationFailed\"}}")));
        var gw = NewGateway(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(gw, CancellationToken.None));
        Assert.AreEqual(400, ex.StatusCode);
        Assert.AreEqual("The class is full.", ex.Message);
    }

    [TestMethod]
    public async Task OurOwnRejectedCredentialsAreNotBlamedOnTheShopper()
    {
        var handler = new StubHandler(r => TokenOrElse(r, () =>
            Json(HttpStatusCode.Forbidden, "{\"Error\":{\"Message\":\"nope\",\"Code\":\"DeniedAccess\"}}")));
        var gw = NewGateway(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(gw, CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
    }

    [TestMethod]
    public async Task ARefusedTokenIsReissuedOnceAndTheCallRepeated()
    {
        var calls = 0;
        var handler = new StubHandler(r => TokenOrElse(r, () => ++calls == 1
            ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}")
            : Json(HttpStatusCode.OK, "{\"Visit\":{\"Id\":7,\"ClassId\":1,\"ClientId\":\"c\"}}")));
        var gw = NewGateway(handler);

        var result = await Book(gw, CancellationToken.None);
        Assert.AreEqual(7L, result.Visit!.Id);
        Assert.AreEqual(2, handler.Paths.FindAll(p => p.EndsWith("/usertoken/issue")).Count);
    }

    [TestMethod]
    public async Task TheTokenIsIssuedOnceForManyCalls()
    {
        var handler = new StubHandler(r => TokenOrElse(r, () => Json(HttpStatusCode.OK, "{\"Visit\":{\"Id\":7}}")));
        var gw = NewGateway(handler);

        for (var i = 0; i < 3; i++) await Book(gw, CancellationToken.None);
        Assert.AreEqual(1, handler.Paths.FindAll(p => p.EndsWith("/usertoken/issue")).Count);
    }
}
