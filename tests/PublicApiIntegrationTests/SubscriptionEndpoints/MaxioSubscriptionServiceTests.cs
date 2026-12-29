using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public int PostCount;
        public Func<HttpResponseMessage> OnPost = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            string? json = null;
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref PostCount);
                return Task.FromResult(OnPost());
            }
            if (path.Contains("/products.json"))
                json = """[{"product":{"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
            else if (path.Contains("/customers/lookup.json"))
                json = """{"customer":{"id":1,"reference":"u1"}}""";
            else if (path.Contains("/subscriptions.json"))
                json = "[]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json ?? "{}", System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static MaxioSubscriptionService Build(Stub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
        };
        options.Server.Production.Us.BaseUrl = "https://stub.invalid";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        return new MaxioSubscriptionService(client,
            Options.Create(new MaxioSettings { ApiKey = "test", Subdomain = "s", ProductFamilyHandle = "fam" }),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    [TestMethod]
    public async Task WriteAnswered503_IsSentOnce_AndReportsUnknownOutcome()
    {
        var stub = new Stub();
        var service = Build(stub);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SubscribeAsync(new Subscriber("u1", "u1@example.com"), "basic-plan", CancellationToken.None));

        Assert.AreEqual(502, ex.StatusCode);
        Assert.AreEqual(1, stub.PostCount);
    }

    [TestMethod]
    public async Task WriteWithDroppedConnection_IsSentOnce_AndReportsUnknownOutcome()
    {
        var stub = new Stub { OnPost = () => throw new HttpRequestException("connection reset") };
        var service = Build(stub);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SubscribeAsync(new Subscriber("u1", "u1@example.com"), "basic-plan", CancellationToken.None));

        Assert.AreEqual(502, ex.StatusCode);
        StringAssert.Contains(ex.Message, "outcome is unknown");
        Assert.AreEqual(1, stub.PostCount);
    }

    [TestMethod]
    public async Task PlanNotOffered_IsRefusedBeforeAnyWrite()
    {
        var stub = new Stub();
        var service = Build(stub);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SubscribeAsync(new Subscriber("u1", "u1@example.com"), "not-a-plan", CancellationToken.None));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.AreEqual(0, stub.PostCount);
    }

    [TestMethod]
    public async Task SwitchOfSomeoneElsesSubscription_Is404_WithoutWrite()
    {
        var stub = new Stub();
        var service = Build(stub);

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SwitchAsync(new Subscriber("u1", "u1@example.com"), 999, "basic-plan", CancellationToken.None));

        Assert.AreEqual(404, ex.StatusCode);
        Assert.AreEqual(0, stub.PostCount);
    }
}
