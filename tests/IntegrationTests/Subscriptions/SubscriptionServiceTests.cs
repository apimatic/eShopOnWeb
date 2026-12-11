using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Subscriptions;

public class SubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path)> Calls { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath));
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string ProductsJson =
        """[{"product":{"id":1,"handle":"plan-a","name":"Plan A","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";

    private static (SubscriptionService Service, StubHandler Handler, CatalogContext Db) Build(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled()
        });
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var settings = new MaxioSettings { ApiKey = "test-key", Subdomain = "site", ProductFamilyHandle = "fam" };
        return (new SubscriptionService(client, db, settings, NullLogger<SubscriptionService>.Instance), handler, db);
    }

    private static readonly SubscriberIdentity User = new("USER1", "user1@example.com", "user1", "Shopper");

    [Fact]
    public async Task Subscribe_RejectsHandleNotInPlanList_WithoutWriting()
    {
        var (service, handler, _) = Build(r => Json(HttpStatusCode.OK, ProductsJson));

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() =>
            service.SubscribeAsync(User, "not-offered", CancellationToken.None));

        Assert.Equal(SubscriptionFailure.InvalidPlan, ex.Failure);
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureOnCreateSubscription_IsUnknownOutcome_ClaimStaysPending_SingleSend()
    {
        var (service, handler, db) = Build(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json(HttpStatusCode.OK, ProductsJson);
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, """{"customer":{"id":5}}""");
            if (r.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json")) throw new HttpRequestException("connection reset");
            if (path.EndsWith("/subscriptions/lookup.json")) return Json(HttpStatusCode.NotFound, "{}");
            if (path.Contains("customers/5/subscriptions")) return Json(HttpStatusCode.OK, "[]");
            return Json(HttpStatusCode.NotFound, "{}");
        });

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() =>
            service.SubscribeAsync(User, "plan-a", CancellationToken.None));

        Assert.Equal(SubscriptionFailure.OutcomeUnknown, ex.Failure);
        Assert.Equal(1, handler.Calls.Count(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/subscriptions.json")));
        var claim = await db.MaxioSubscriptionClaims.SingleAsync();
        Assert.Equal(LinkStatus.Pending, claim.Status);
    }

    [Fact]
    public async Task Subscribe_ExistingReadyClaim_ReturnsExistingSubscription_WithoutCreating()
    {
        var (service, handler, db) = Build(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json(HttpStatusCode.OK, ProductsJson);
            if (path.Contains("customers/lookup")) return Json(HttpStatusCode.OK, """{"customer":{"id":5}}""");
            if (path.EndsWith("/subscriptions/9.json"))
                return Json(HttpStatusCode.OK, """{"subscription":{"id":9,"state":"active","product_price_in_cents":2900,"product":{"handle":"plan-a","name":"Plan A"}}}""");
            return Json(HttpStatusCode.NotFound, "{}");
        });
        db.MaxioCustomerLinks.Add(new MaxioCustomerLink { UserKey = "USER1", Reference = "r", MaxioCustomerId = 5, Status = LinkStatus.Ready, CreatedAt = DateTimeOffset.UtcNow });
        db.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim { UserKey = "USER1", PlanHandle = "plan-a", Reference = "s", MaxioSubscriptionId = 9, Status = LinkStatus.Ready, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        var result = await service.SubscribeAsync(User, "plan-a", CancellationToken.None);

        Assert.True(result.AlreadySubscribed);
        Assert.Equal(9, result.Subscription.SubscriptionId);
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Post);
    }
}
