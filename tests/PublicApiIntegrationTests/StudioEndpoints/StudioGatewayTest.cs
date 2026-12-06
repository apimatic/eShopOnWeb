using System;
using System.Collections.Generic;
using System.Linq;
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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClientApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The gateway against a transport that fails: the only seam used is the HttpClient handler, so the
/// failure of the connection is injected without inventing any Mindbody answer for the success paths.
/// </summary>
[TestClass]
public class StudioGatewayTest
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; init; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = Responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class Monitor : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } = new() { ApiKey = "test-key", SiteId = "1", Username = "staff", Password = "pw" };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (MindbodyGateway Gateway, MindbodyPublicApiClient Client) Build(Handler handler)
    {
        var client = new MindbodyPublicApiClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MindbodyPublicApiClientOptions { ApiKey = "test-key" });
        return (new MindbodyGateway(client, new Monitor(), TimeProvider.System, NullLogger<MindbodyGateway>.Instance), client);
    }

    private static AddClientOperationRequest Add(string token) => new()
    {
        SiteId = "1",
        Authorization = token,
        Body = new AddClientRequest { FirstName = "A", LastName = "B", Email = "a@example.com" },
    };

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsSentOnceAndReportedAsUnknown()
    {
        var handler = new Handler
        {
            Responder = request => request.RequestUri!.AbsolutePath.EndsWith("usertoken/issue")
                ? Json("{\"AccessToken\":\"t\",\"Expires\":\"2099-01-01T00:00:00Z\"}")
                : throw new HttpRequestException("connection reset"),
        };
        var (gateway, client) = Build(handler);

        await Assert.ThrowsExceptionAsync<MindbodyUnreachableException>(() =>
            gateway.WriteAsync((token, options, ct) => client.ClientApi.AddClient(Add(token), options, ct), CancellationToken.None));

        // the write is never resent by the SDK: the application settles it by re-reading
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("client/addclient")));
    }

    [TestMethod]
    public async Task ARejectedTokenIsReplacedOnceAndTheCallSentAgain()
    {
        var tokens = 0;
        var handler = new Handler
        {
            Responder = request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("usertoken/issue"))
                    return Json("{\"AccessToken\":\"t" + (++tokens) + "\",\"Expires\":\"2099-01-01T00:00:00Z\"}");
                return request.Headers.TryGetValues("authorization", out var values) && values.Single() == "t1"
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}", Encoding.UTF8, "application/json") }
                    : Json("{\"Client\":{\"Id\":\"42\"}}");
            },
        };
        var (gateway, client) = Build(handler);

        var response = await gateway.WriteAsync((token, options, ct) => client.ClientApi.AddClient(Add(token), options, ct), CancellationToken.None);

        Assert.AreEqual("42", response.Client?.Id);
        Assert.AreEqual(2, tokens);
    }

    [TestMethod]
    public async Task AProviderRefusalKeepsItsReasonAndSortsCredentialFaultsFromCallerFaults()
    {
        var handler = new Handler
        {
            Responder = request => request.RequestUri!.AbsolutePath.EndsWith("usertoken/issue")
                ? Json("{\"AccessToken\":\"t\",\"Expires\":\"2099-01-01T00:00:00Z\"}")
                : new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"Error\":{\"Message\":\"Client not found\",\"Code\":\"ClientNotFound\"}}", Encoding.UTF8, "application/json"),
                },
        };
        var (gateway, client) = Build(handler);

        var ex = await Assert.ThrowsExceptionAsync<MindbodyRefusalException>(() =>
            gateway.WriteAsync((token, options, ct) => client.ClientApi.AddClient(Add(token), options, ct), CancellationToken.None));

        Assert.AreEqual("ClientNotFound", ex.Code);
        Assert.AreEqual(HttpStatusCode.BadRequest, ex.Status);
        Assert.AreEqual(HttpStatusCode.FailedDependency, new MindbodyRefusalException(403, null, null).Status);
    }
}
