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
using MindbodyPublicApi;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// How the gateway treats a write whose connection fails: the SDK sends it once, and the caller is told the outcome is unknown
/// (so it settles it) rather than "failed". The wire is a stub handler, which is the SDK's own seam; no Mindbody answer is invented
/// for the app itself.
/// </summary>
[TestClass]
public class MindbodyGatewayTest
{
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var response = _respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class Monitor : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } = new() { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private static HttpResponseMessage Token() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"TokenType\":\"Bearer\",\"AccessToken\":\"t\",\"Expires\":\"2099-01-01T00:00:00Z\"}", Encoding.UTF8, "application/json"),
    };

    private static MindbodyGateway Gateway(Handler handler)
    {
        var client = new MindbodyPublicApiClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, new MindbodyPublicApiClientOptions
        {
            ApiKey = "k",
            Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 3, Delay = TimeSpan.FromMilliseconds(1), MaxJitter = TimeSpan.Zero },
        });
        var monitor = new Monitor();
        var tokens = new StaffTokenProvider(client, monitor, TimeProvider.System, NullLogger<StaffTokenProvider>.Instance);
        return new MindbodyGateway(client, tokens, monitor, NullLogger<MindbodyGateway>.Instance);
    }

    private static Task<AddClientToClassResponse> Book(MindbodyGateway gateway) =>
        gateway.Write("AddClientToClass", c => c.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            Body = new AddClientToClassRequest { ClientId = "100", ClassId = 1 },
        }, c.Options, c.Ct), CancellationToken.None);

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsSentOnceAndReportedAsUnknown()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("usertoken") ? Token() : throw new HttpRequestException("connection reset"));
        var gateway = Gateway(handler);

        await Assert.ThrowsExceptionAsync<UnknownOutcomeException>(() => Book(gateway));

        var posts = handler.Requests.FindAll(r => r.Path.Contains("addclienttoclass", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(1, posts.Count, "the SDK must not resend a booking");
    }

    [TestMethod]
    public async Task AWriteAnsweredWithAServerErrorIsSentOnceAndReportedAsUnknown()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("usertoken") ? Token() : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var gateway = Gateway(handler);

        await Assert.ThrowsExceptionAsync<UnknownOutcomeException>(() => Book(gateway));
        Assert.AreEqual(1, handler.Requests.FindAll(r => r.Path.Contains("addclienttoclass", StringComparison.OrdinalIgnoreCase)).Count);
    }

    [TestMethod]
    public async Task AWriteAnsweredWithAnUnreadableSuccessBodyIsReportedAsUnknown()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("usertoken") ? Token()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Visit\":\"not an object\"}", Encoding.UTF8, "application/json") });
        var gateway = Gateway(handler);

        await Assert.ThrowsExceptionAsync<UnknownOutcomeException>(() => Book(gateway));
    }

    [TestMethod]
    public async Task AStudioRefusalOfTheCallersRequestIsA4xxWithAReason()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("usertoken") ? Token()
            : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"Error\":{\"Message\":\"secret detail\",\"Code\":\"ClassFull\"}}", Encoding.UTF8, "application/json") });
        var gateway = Gateway(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(gateway));
        Assert.AreEqual(400, ex.StatusCode);
        StringAssert.Contains(ex.Message, "ClassFull");
        Assert.IsFalse(ex.Message.Contains("secret detail"), "the provider's message text is not passed on");
    }

    [TestMethod]
    public async Task OurOwnRefusedCredentialsAreNotTheCallersFault()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath.Contains("usertoken") ? Token() : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var gateway = Gateway(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(gateway));
        Assert.AreEqual(502, ex.StatusCode);
    }

    [TestMethod]
    public async Task ARefusedStaffTokenOnAReadIsReissuedOnce()
    {
        var tokenCalls = 0;
        var readCalls = 0;
        var handler = new Handler(r =>
        {
            if (r.RequestUri!.AbsolutePath.Contains("usertoken")) { tokenCalls++; return Token(); }
            return ++readCalls == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Locations\":[]}", Encoding.UTF8, "application/json") };
        });
        var gateway = Gateway(handler);

        var response = await gateway.Read(c => c.Client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
        }, c.Options, c.Ct), CancellationToken.None);

        Assert.IsNotNull(response.Locations);
        Assert.AreEqual(2, tokenCalls);
    }
}
