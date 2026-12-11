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
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Subscriptions;

public class MaxioSubscriptionServiceTests
{
    private const string PlansJson =
        """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
    private const string CustomerJson = """{"customer":{"id":77,"reference":"user@test.com","email":"user@test.com"}}""";
    private const string SubscriptionJson =
        """{"subscription":{"id":5,"state":"active","reference":"user@test.com|eshop-pro","next_assessment_at":"2027-01-01T00:00:00Z","product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}""";

    private sealed class Stub : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => throw new InvalidOperationException();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(Responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static MaxioSubscriptionService Create(Stub stub)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
            });
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test",
            Subdomain = "test",
            ProductFamilyHandle = "family",
        });
        return new MaxioSubscriptionService(client, options, new Converge(), NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static readonly SubscriberIdentity User = new("user@test.com", "user@test.com", "User", "Test");

    [Fact]
    public async Task ListsPlansFromBilling()
    {
        var stub = new Stub { Responder = _ => Json(HttpStatusCode.OK, PlansJson) };
        var plans = await Create(stub).ListPlansAsync(CancellationToken.None);
        Assert.Equal(new[] { "eshop-pro", "basic-plan" }, plans.Select(p => p.Handle));
        Assert.Equal(29900, plans[0].PriceInCents);
    }

    [Fact]
    public async Task UnknownPlanIsRejectedBeforeAnyCustomerIsCreated()
    {
        var stub = new Stub { Responder = _ => Json(HttpStatusCode.OK, PlansJson) };
        var ex = await Assert.ThrowsAsync<SubscriptionException>(
            () => Create(stub).SubscribeAsync(User, "nope", CancellationToken.None));
        Assert.Equal(SubscriptionFailureKind.InvalidRequest, ex.Kind);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task ExistingSubscriptionIsTheSuccessAndNothingIsWritten()
    {
        var stub = new Stub
        {
            Responder = r => r.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/products.json") => Json(HttpStatusCode.OK, PlansJson),
                "/customers/lookup.json" => Json(HttpStatusCode.OK, CustomerJson),
                "/customers/77/subscriptions.json" => Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]"),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            }
        };
        var info = await Create(stub).SubscribeAsync(User, "eshop-pro", CancellationToken.None);
        Assert.Equal(5, info.Id);
        Assert.Equal("active", info.State);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task DroppedConnectionOnCreateIsSettledByFindingTheRecord()
    {
        var created = false;
        var stub = new Stub();
        stub.Responder = r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json")) return Json(HttpStatusCode.OK, PlansJson);
            if (path == "/customers/lookup.json") return Json(HttpStatusCode.OK, CustomerJson);
            if (path == "/customers/77/subscriptions.json")
                return Json(HttpStatusCode.OK, created ? "[" + SubscriptionJson + "]" : "[]");
            if (path == "/subscriptions.json")
            {
                created = true; // the provider acted, then the connection died
                throw new HttpRequestException("connection reset");
            }
            return Json(HttpStatusCode.NotFound, "{}");
        };
        var info = await Create(stub).SubscribeAsync(User, "eshop-pro", CancellationToken.None);
        Assert.Equal(5, info.Id);
        Assert.Single(stub.Calls, c => c == "POST /subscriptions.json");
    }

    [Fact]
    public async Task UnknownCustomerHasNoSubscriptionsAndNothingIsCreated()
    {
        var stub = new Stub { Responder = _ => Json(HttpStatusCode.NotFound, "{}") };
        var list = await Create(stub).ListSubscriptionsAsync(User, CancellationToken.None);
        Assert.Empty(list);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task ProviderServerErrorIsReportedAsUnavailable()
    {
        var stub = new Stub { Responder = _ => Json(HttpStatusCode.InternalServerError, "{}") };
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Create(stub).ListPlansAsync(CancellationToken.None));
        Assert.Equal(SubscriptionFailureKind.Unavailable, ex.Kind);
    }
}
