using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The gateway's handling of a failing connection, with the HTTP transport faked (no network).</summary>
[TestClass]
public class MindbodyGatewayTest
{
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();
        public List<string> Hosts { get; } = new();

        public Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            Hosts.Add(request.RequestUri.Host);
            return Task.FromResult(_respond(request));
        }
    }

    private sealed class Monitor : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } =
            new() { ApiKey = "test-key", SiteId = "-99", Username = "staff", Password = "secret", BaseUrl = "https://stub.invalid" };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static (MindbodyGateway Gateway, Handler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> otherwise)
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json("{\"AccessToken\":\"t\",\"TokenType\":\"Bearer\",\"Expires\":\"2999-01-01T00:00:00Z\"}")
            : otherwise(r));
        var monitor = new Monitor();
        var client = MindbodyGateway.CreateClient(new HttpClient(handler), monitor, NullLoggerFactory.Instance);
        return (new MindbodyGateway(client, monitor, NullLogger<MindbodyGateway>.Instance), handler);
    }

    private static Task<object> Book(MindbodyGateway gateway) =>
        gateway.WriteAsync<object>(async (c, ro, tk) => await gateway.Client.ClassApi.AddClientToClass(
            new AddClientToClassOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Token,
                Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 2 },
            }, ro, tk), CancellationToken.None);

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsAnUnknownOutcomeAndIsSentOnlyOnce()
    {
        var (gateway, handler) = Create(_ => throw new HttpRequestException("connection reset"));

        await Assert.ThrowsExceptionAsync<MindbodyOutcomeUnknownException>(() => Book(gateway));

        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/class/addclienttoclass")));
    }

    [TestMethod]
    public async Task AReadWhoseConnectionFailsIsReportedAsUnavailable()
    {
        var (gateway, _) = Create(_ => throw new HttpRequestException("connection reset"));

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.ReadAsync(
            async (c, ro, tk) => await gateway.Client.ClassApi.GetClasses(
                new GetClassesOperationRequest { SiteId = c.SiteId, Authorization = c.Token }, ro, tk), CancellationToken.None));

        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public async Task AnExpiredStaffTokenIsReissuedOnceAndTheCallRepeated()
    {
        var calls = 0;
        var (gateway, handler) = Create(_ => ++calls == 1
            ? Json("{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}", HttpStatusCode.Unauthorized)
            : Json("{\"Classes\":[]}"));

        var response = await gateway.ReadAsync(
            async (c, ro, tk) => await gateway.Client.ClassApi.GetClasses(
                new GetClassesOperationRequest { SiteId = c.SiteId, Authorization = c.Token }, ro, tk), CancellationToken.None);

        Assert.IsNotNull(response.Classes);
        Assert.AreEqual(2, handler.Requests.Count(r => r.Path.EndsWith("/usertoken/issue")));
        Assert.AreEqual(2, handler.Requests.Count(r => r.Path.EndsWith("/class/classes")));
    }

    [TestMethod]
    public async Task ABusinessRefusalCarriesTheStudiosReason()
    {
        var (gateway, _) = Create(_ => Json("{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"ValidationFailed\"}}", HttpStatusCode.BadRequest));

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(gateway));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.AreEqual("Class is full", ex.Message);
    }

    [TestMethod]
    public async Task TheBaseUrlOverrideIsUsedVerbatim()
    {
        var (gateway, handler) = Create(_ => Json("{\"Classes\":[]}"));
        await gateway.ReadAsync(async (c, ro, tk) => await gateway.Client.ClassApi.GetClasses(
            new GetClassesOperationRequest { SiteId = c.SiteId, Authorization = c.Token }, ro, tk), CancellationToken.None);
        Assert.IsTrue(handler.Hosts.Count > 0);
        Assert.IsTrue(handler.Hosts.All(h => h == "stub.invalid"));
    }
}
