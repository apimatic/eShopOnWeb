using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Failure-path tests only: the happy path is exercised against the real Maxio sandbox. These put a
/// stub on the HTTP seam to produce failures the sandbox cannot (a dropped connection).
/// </summary>
[TestClass]
public class BillingFailurePathTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class NullLogger<T> : IAppLogger<T>
    {
        public void LogInformation(string message, params object[] args) { }
        public void LogWarning(string message, params object[] args) { }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static CatalogContext NewContext() =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static BillingService NewService(StubHandler handler, CatalogContext db)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            });
        return new BillingService(client, new EfRepository<CatalogBrand>(db), db, new NullLogger<BillingService>());
    }

    private static string Subscription(string state) =>
        "{\"subscription\":{\"id\":5,\"state\":\"" + state + "\",\"customer\":{\"id\":1},\"product\":{\"handle\":\"p\"}}}";

    [TestMethod]
    public async Task Pause_WhenConnectionDropsAfterSend_SettlesTheOutcomeByReReading()
    {
        var reads = 0;
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, "{\"customer\":{\"id\":1,\"reference\":\"shopper@x.test\"}}");
            if (req.Method == HttpMethod.Post && path.EndsWith("/hold.json")) throw new HttpRequestException("connection reset");
            if (path.EndsWith("/subscriptions/5.json"))
                return Json(HttpStatusCode.OK, Subscription(++reads <= 1 ? "active" : "on_hold")); // the write landed
            return Json(HttpStatusCode.NotFound, "{}");
        });

        var result = await NewService(handler, NewContext()).PauseAsync("shopper@x.test", 5, CancellationToken.None);

        Assert.AreEqual("on_hold", result.State);
        Assert.AreEqual(1, handler.Requests.FindAll(r => r.Method == HttpMethod.Post).Count, "the write was not sent twice");
    }

    [TestMethod]
    public async Task Pause_WhenConnectionDropsAndNothingChanged_SendsOnceMoreThenReportsUnknown()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, "{\"customer\":{\"id\":1}}");
            if (req.Method == HttpMethod.Post) throw new HttpRequestException("connection reset");
            return Json(HttpStatusCode.OK, Subscription("active"));
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => NewService(handler, NewContext()).PauseAsync("shopper@x.test", 5, CancellationToken.None));

        Assert.AreEqual(502, ex.StatusCode);
        StringAssert.Contains(ex.Message, "unknown");
        Assert.AreEqual(2, handler.Requests.FindAll(r => r.Method == HttpMethod.Post).Count);
    }

    [TestMethod]
    public async Task AnotherShoppersSubscription_IsReportedAsNotFound()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, "{\"customer\":{\"id\":2}}");
            return Json(HttpStatusCode.OK, Subscription("active")); // belongs to customer 1
        });

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(
            () => NewService(handler, NewContext()).GetSubscriptionAsync("shopper@x.test", 5, CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
    }

    [TestMethod]
    public async Task Provider401_IsNotPassedToTheCallerAsTheirOwnFault()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.Unauthorized, "{}"));

        var ex = await Assert.ThrowsExceptionAsync<MaxioFailure>(
            () => NewService(handler, NewContext()).ListPlansAsync(CancellationToken.None));

        Assert.AreEqual(502, ex.StatusCode);
    }

    [TestMethod]
    public void Settings_RefuseToStartWhenACredentialIsBlank()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = " ",
            ["Maxio:Subdomain"] = "site",
            ["Maxio:Environment"] = "sandbox",
        }).Build();

        Assert.ThrowsException<InvalidOperationException>(() => new ServiceCollection().AddMaxioBilling(config));
    }

    [TestMethod]
    public async Task BaseUrl_WhenSet_IsUsedVerbatimInsteadOfTheSubdomainAddress()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "ignored",
            ["Maxio:Environment"] = "sandbox",
            ["Maxio:BaseUrl"] = "https://mock.example.test:8443/prefix",
        }).Build();
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{\"site\":{}}"));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(config);
        services.AddHttpClient(nameof(MaxioAdvancedBillingClient)).ConfigurePrimaryHttpMessageHandler(() => handler);

        var client = services.BuildServiceProvider().GetRequiredService<MaxioAdvancedBillingClient>();
        await client.Sites.ReadSite();

        var uri = handler.Requests[0].RequestUri!;
        Assert.AreEqual("mock.example.test", uri.Host);
        Assert.AreEqual(8443, uri.Port);
        StringAssert.StartsWith(uri.AbsolutePath, "/prefix/");
    }
}
