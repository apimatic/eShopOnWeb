using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The gateway against a transport that fails or answers on cue: the real SDK, a fake network.</summary>
[TestClass]
public class MindbodyGatewayTest
{
    private sealed class FakeNetwork : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public int TokenLifetimeMinutes { get; set; } = 24 * 60;
        public Func<HttpRequestMessage, HttpResponseMessage>? Other { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int count;
            lock (Calls)
            {
                Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
                count = Calls.Count;
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue"))
            {
                var expires = DateTimeOffset.UtcNow.AddMinutes(TokenLifetimeMinutes).ToString("yyyy-MM-ddTHH:mm:ssZ");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"t{count}\",\"Expires\":\"{expires}\"}}")
                });
            }
            return Task.FromResult(Other!(request));
        }
    }

    private sealed class TestMonitor : IOptionsMonitor<MindbodySettings>
    {
        public TestMonitor(MindbodySettings value) => CurrentValue = value;
        public MindbodySettings CurrentValue { get; }
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private static MindbodyGateway GatewayOver(FakeNetwork net) => new(
        new TestMonitor(new MindbodySettings { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" }),
        NullLoggerFactory.Instance, net);

    private static Task<MindbodyPublicApi.Models.AddClientToClassResponse> AddToClass(MindbodyGateway gw, string token) =>
        gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            Authorization = token,
            Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 2 },
        });

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsAnUnknownOutcomeAndIsSentOnce()
    {
        var net = new FakeNetwork { Other = _ => throw new HttpRequestException("connection reset") };
        using var gw = GatewayOver(net);

        await Assert.ThrowsExceptionAsync<WriteOutcomeUnknownException>(() => gw.WriteAsync(t => AddToClass(gw, t), CancellationToken.None));

        Assert.AreEqual(1, net.Calls.Count(c => c == "POST /public/v6/class/addclienttoclass"), "a failed write must not be resent");
    }

    [TestMethod]
    public async Task AWriteWhoseAnswerCannotBeReadIsAnUnknownOutcome()
    {
        var net = new FakeNetwork { Other = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Visit\":{\"StartDateTime\":\"not a date\"}}") } };
        using var gw = GatewayOver(net);

        await Assert.ThrowsExceptionAsync<WriteOutcomeUnknownException>(() => gw.WriteAsync(t => AddToClass(gw, t), CancellationToken.None));
    }

    [TestMethod]
    public async Task AProviderRefusalCarriesItsReasonToTheCaller()
    {
        var net = new FakeNetwork
        {
            Other = _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"Error\":{\"Message\":\"Registration for the class is full.\",\"Code\":\"ClassSignUpsFull\"}}")
            }
        };
        using var gw = GatewayOver(net);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gw.WriteAsync(t => AddToClass(gw, t), CancellationToken.None));
        Assert.AreEqual(422, ex.StatusCode);
        Assert.AreEqual("Registration for the class is full.", ex.Message);
    }

    [TestMethod]
    public async Task OurOwnRejectedCredentialsAreNotBlamedOnTheCaller()
    {
        var net = new FakeNetwork { Other = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") } };
        using var gw = GatewayOver(net);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gw.WriteAsync(t => AddToClass(gw, t), CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
    }

    [TestMethod]
    public async Task ATokenIsReusedWhileFreshAndReissuedBeforeItExpires()
    {
        var net = new FakeNetwork();
        using var gw = GatewayOver(net);

        var first = await gw.GetTokenAsync(CancellationToken.None);
        var again = await gw.GetTokenAsync(CancellationToken.None);
        Assert.AreEqual(first, again);
        Assert.AreEqual(1, net.Calls.Count(c => c.EndsWith("/usertoken/issue")));

        // a token about to expire (inside the refresh margin) is replaced, so a long-running process never uses a stale one
        net.TokenLifetimeMinutes = 5;
        using var gw2 = GatewayOver(net);
        var a = await gw2.GetTokenAsync(CancellationToken.None);
        var b = await gw2.GetTokenAsync(CancellationToken.None);
        Assert.AreNotEqual(a, b);
    }

    [TestMethod]
    public async Task AReadIsRetriedOnceWithANewTokenWhenTheStudioRejectsTheToken()
    {
        var reads = 0;
        var net = new FakeNetwork
        {
            Other = _ => Interlocked.Increment(ref reads) == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Classes\":[]}") }
        };
        using var gw = GatewayOver(net);

        var result = await gw.ReadAsync(t => gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest { Authorization = t }), CancellationToken.None);

        Assert.AreEqual(0, result.Classes!.Count);
        Assert.AreEqual(2, net.Calls.Count(c => c.EndsWith("/usertoken/issue")));
    }
}
