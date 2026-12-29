using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class MaxioSubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string Products = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"require_credit_card":false}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"u1","email":"a@b.c"}}""";

    private static MaxioSubscriptionService Create(StubHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions { BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" } });
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, settings, new Turns(), NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static readonly Subscriber User = new("u1", "user", "a.b@c.d");

    [Fact]
    public async Task Subscribe_WhenLiveSubscriptionOnPlanExists_ReturnsItWithoutCreating()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/product_families/") => Json(HttpStatusCode.OK, Products),
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/7/subscriptions") => Json(HttpStatusCode.OK,
                """[{"subscription":{"id":99,"state":"active","product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900}}}]"""),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });

        var result = await Create(handler).SubscribeAsync(User, "eshop-pro", default);

        Assert.False(result.Created);
        Assert.Equal(99, result.Subscription.SubscriptionId);
        Assert.DoesNotContain(handler.Requests, x => x.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_Is400_AndNothingIsWritten()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, Products));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Create(handler).SubscribeAsync(User, "nope", default));
        Assert.Equal(400, ex.StatusCode);
        Assert.DoesNotContain(handler.Requests, x => x.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Cancel_SubscriptionOfSomeoneElse_Is404()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/7/subscriptions") => Json(HttpStatusCode.OK, "[]"),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Create(handler).CancelAsync(User, 5, default));
        Assert.Equal(404, ex.StatusCode);
        Assert.DoesNotContain(handler.Requests, x => x.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Cancel_Write_IsSentOnce_WhenMaxioAnswers503()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("/customers/lookup") => Json(HttpStatusCode.OK, Customer),
            var p when p.Contains("/customers/7/subscriptions") => Json(HttpStatusCode.OK,
                """[{"subscription":{"id":5,"state":"active","product":{"handle":"basic-plan"}}}]"""),
            _ => Json(HttpStatusCode.ServiceUnavailable, "{}"),
        });
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Create(handler).CancelAsync(User, 5, default));
        Assert.Equal(502, ex.StatusCode);
        Assert.Equal(1, handler.Requests.Count(x => x.Method != HttpMethod.Get));
    }

    [Fact]
    public void Settings_MissingApiKey_FailsValidation()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { Subdomain = "s", ProductFamilyHandle = "f" });
        Assert.True(result.Failed);
    }

    [Fact]
    public void Settings_BaseUrlWithoutSubdomain_IsValid()
    {
        var result = new MaxioSettingsValidator().Validate(null,
            new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" });
        Assert.True(result.Succeeded);
    }
}
