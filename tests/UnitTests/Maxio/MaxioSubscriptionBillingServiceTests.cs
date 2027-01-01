using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSubscriptionBillingServiceTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content?.ReadAsStringAsync(ct).Result;
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            var response = responder(request, body);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string ProductsJson = """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900}},{"product":{"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]""";

    private static string SubJson(int id, string handle, string state, string reference) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"customer\":{\"id\":7,\"reference\":\"" + reference + "\"},\"product\":{\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\",\"price_in_cents\":100}}}";

    private static MaxioSubscriptionBillingService Create(StubHandler handler)
    {
        var sdk = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 0 },
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, sdk);
        var options = Options.Create(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionBillingService(client, options, NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static readonly SubscriberIdentity User = new("u1", "u1@example.com");

    [Fact]
    public async Task Subscribe_ReturnsHeldSubscription_WithoutCreatingAnother()
    {
        var handler = new StubHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/products.json") => Json(HttpStatusCode.OK, ProductsJson),
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"eshop-u1"}}"""),
            var p when p.Contains("customers/7/subscriptions") => Json(HttpStatusCode.OK, "[" + SubJson(11, "eshop-pro", "active", "eshop-u1") + "]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });

        var result = await Create(handler).SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.False(result.Created);
        Assert.Equal(11, result.Subscription.SubscriptionId);
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.OK, ProductsJson));

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => Create(handler).SubscribeAsync(User, "not-a-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.InvalidRequest, ex.Kind);
        Assert.DoesNotContain(handler.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_SendingEachWriteOnce()
    {
        var handler = new StubHandler((req, _) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Json(HttpStatusCode.OK, ProductsJson);
            if (p.Contains("customers/lookup")) return Json(HttpStatusCode.NotFound, "{}");
            if (p.EndsWith("/customers.json")) return Json(HttpStatusCode.Created, """{"customer":{"id":7,"reference":"eshop-u1"}}""");
            if (p.Contains("customers/7/subscriptions")) return Json(HttpStatusCode.OK, "[]");
            if (p.EndsWith("/subscriptions.json")) return Json(HttpStatusCode.Created, SubJson(12, "eshop-pro", "active", "eshop-u1").Replace("\"state\"", "\"next_assessment_at\":\"2027-02-01T00:00:00Z\",\"state\""));
            return Json(HttpStatusCode.InternalServerError, "{}");
        });

        var result = await Create(handler).SubscribeAsync(User, "eshop-pro", CancellationToken.None);

        Assert.True(result.Created);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        var posts = handler.Calls.Where(c => c.Method == HttpMethod.Post).ToList();
        Assert.Equal(2, posts.Count);
        Assert.Contains("\"customer_reference\":\"eshop-u1\"", posts[1].Body);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", posts[1].Body);
    }

    [Fact]
    public async Task Cancel_OfSomeoneElsesSubscription_IsNotFound_AndNeverWrites()
    {
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.OK, SubJson(5, "eshop-pro", "active", "eshop-other")));

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => Create(handler).CancelAsync(User, 5, CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.NotFound, ex.Kind);
        Assert.DoesNotContain(handler.Calls, c => c.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Switch_CanceledSubscription_IsConflict()
    {
        var handler = new StubHandler((req, _) => req.RequestUri!.AbsolutePath.Contains("/products.json")
            ? Json(HttpStatusCode.OK, ProductsJson)
            : Json(HttpStatusCode.OK, SubJson(5, "eshop-pro", "canceled", "eshop-u1")));

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => Create(handler).SwitchPlanAsync(User, 5, "basic-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.Conflict, ex.Kind);
    }

    [Fact]
    public async Task ProviderServerError_OnWrite_IsUnavailable_AndNotResent()
    {
        var handler = new StubHandler((req, _) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p.Contains("/products.json")) return Json(HttpStatusCode.OK, ProductsJson);
            if (req.Method == HttpMethod.Get && p.Contains("/subscriptions/5")) return Json(HttpStatusCode.OK, SubJson(5, "eshop-pro", "active", "eshop-u1"));
            return Json(HttpStatusCode.ServiceUnavailable, "{}");
        });

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => Create(handler).SwitchPlanAsync(User, 5, "basic-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.Unavailable, ex.Kind);
        Assert.Equal(1, handler.Calls.Count(c => c.Method == HttpMethod.Post));
    }
}
