using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.MaxioEndpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.MaxioEndpoints;

/// <summary>
/// Fails the connection (transport only; the service under test is the real one) on a write after
/// the provider may have acted, and checks the outcome is settled by re-reading Maxio.
/// </summary>
[TestClass]
public class UnknownOutcomeTest
{
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Calls { get; } = new();
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            return Task.FromResult(_responder(request));
        }
    }

    private static string Sub(string state) =>
        "{\"subscription\":{\"id\":1,\"state\":\"" + state + "\",\"balance_in_cents\":0,\"customer\":{\"id\":2,\"reference\":\"demouser@microsoft.com\"}}}";

    private static MaxioBillingService Service(Handler handler)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
        });
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return new MaxioBillingService(client, db, null!, NullLogger<MaxioBillingService>.Instance);
    }

    [TestMethod]
    public async Task PauseSettlesByReReadingWhenTheConnectionFailsAfterTheWrite()
    {
        var reads = 0;
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) throw new HttpRequestException("connection reset");
            var state = reads++ == 0 ? "active" : "on_hold";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Sub(state), System.Text.Encoding.UTF8, "application/json")
            };
        });

        var result = await Service(handler).Pause("demouser@microsoft.com", 1, CancellationToken.None);

        Assert.AreEqual("on_hold", result.State);
        Assert.AreEqual(1, handler.Calls.FindAll(c => c.StartsWith("POST")).Count, "the write is sent once");
    }

    [TestMethod]
    public async Task PauseReportsAnUnknownOutcomeWhenTheReReadDoesNotSettleIt()
    {
        var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Post) throw new HttpRequestException("connection reset");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Sub("active"), System.Text.Encoding.UTF8, "application/json")
            };
        });

        var ex = await Assert.ThrowsExceptionAsync<MaxioApiException>(
            () => Service(handler).Pause("demouser@microsoft.com", 1, CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(502, ex.StatusCode);
    }

    [TestMethod]
    public async Task ASubscriptionOfAnotherShopperIsNotFound()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Sub("active"), System.Text.Encoding.UTF8, "application/json")
        });

        var ex = await Assert.ThrowsExceptionAsync<MaxioApiException>(
            () => Service(handler).GetSubscription("someone.else@microsoft.com", 1, CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
    }
}
