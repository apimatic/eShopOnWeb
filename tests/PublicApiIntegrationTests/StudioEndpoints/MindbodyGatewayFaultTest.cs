using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Fails the connection of a write after the staff token was issued, to check that the gateway reports
/// "outcome unknown" (which the booking code settles by re-reading the client's schedule) rather than a failure.
/// </summary>
[TestClass]
public class MindbodyGatewayFaultTest
{
    private sealed class FlakyHandler : HttpMessageHandler
    {
        public int WriteAttempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue", StringComparison.OrdinalIgnoreCase))
            {
                var json = $"{{\"AccessToken\":\"token\",\"Expires\":\"{DateTimeOffset.UtcNow.AddHours(24):o}\",\"TokenType\":\"Bearer\"}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
            }
            Interlocked.Increment(ref WriteAttempts);
            throw new HttpRequestException("connection reset");
        }
    }

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsAnUnknownOutcomeAndIsNotResent()
    {
        var handler = new FlakyHandler();
        var settings = Options.Create(new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" });
        var monitor = new StaticMonitor(settings.Value);
        var client = new MindbodyPublicApiClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MindbodyPublicApiClientOptions { ApiKey = "k" });
        var tokens = new StaffTokenProvider(client, monitor, NullLogger<StaffTokenProvider>.Instance);
        var gateway = new MindbodyGateway(client, tokens, monitor, NullLogger<MindbodyGateway>.Instance);

        await Assert.ThrowsExceptionAsync<MindbodyUnknownOutcomeException>(
            () => gateway.AddClientToClassAsync("100", 1, CancellationToken.None));
        Assert.AreEqual(1, handler.WriteAttempts, "a write must be sent once");
    }

    private sealed class StaticMonitor(MindbodySettings value) : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue => value;
        public MindbodySettings Get(string? name) => value;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }
}
