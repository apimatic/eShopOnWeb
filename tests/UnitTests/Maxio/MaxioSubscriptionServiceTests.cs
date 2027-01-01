using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public Func<HttpRequestMessage, (HttpStatusCode, string)> Respond { get; set; } = _ => (HttpStatusCode.NotFound, "{}");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            var (status, body) = Respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
        }
    }

    private static MaxioSubscriptionService Build(Stub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled()
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, settings, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static readonly SubscriptionCaller Caller = new("user-1", "jane.doe@example.com", "jane");

    private const string Plans = """[{"product":{"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";

    private static string Sub(int id, int customerId, string state, string family = "fam") =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"customer\":{\"id\":" + customerId +
        "},\"product\":{\"handle\":\"basic-plan\",\"name\":\"Basic\",\"price_in_cents\":2900,\"product_family\":{\"handle\":\"" + family + "\"}}}}";

    [Fact]
    public async Task Subscribe_returns_existing_live_subscription_without_creating()
    {
        var stub = new Stub();
        stub.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("products.json") => (HttpStatusCode.OK, Plans),
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, """{"customer":{"id":7}}"""),
            var p when p.EndsWith("subscriptions.json") && r.Method == HttpMethod.Get => (HttpStatusCode.OK, "[" + Sub(11, 7, "active") + "]"),
            _ => (HttpStatusCode.InternalServerError, "{}")
        };

        var result = await Build(stub).SubscribeAsync(Caller, "basic-plan", CancellationToken.None);

        Assert.Equal(11, result.Id);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Subscribe_rejects_a_handle_the_plan_list_does_not_offer()
    {
        var stub = new Stub { Respond = _ => (HttpStatusCode.OK, Plans) };

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Build(stub).SubscribeAsync(Caller, "other", CancellationToken.None));

        Assert.Equal(SubscriptionFailure.InvalidPlan, ex.Failure);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Cancel_of_a_subscription_owned_by_another_customer_is_not_found()
    {
        var stub = new Stub();
        stub.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, """{"customer":{"id":7}}"""),
            var p when p.Contains("subscriptions/55.json") => (HttpStatusCode.OK, Sub(55, 999, "active")),
            _ => (HttpStatusCode.InternalServerError, "{}")
        };

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Build(stub).CancelAsync(Caller, 55, CancellationToken.None));

        Assert.Equal(SubscriptionFailure.NotFound, ex.Failure);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Cancel_of_an_already_canceled_subscription_succeeds_without_writing()
    {
        var stub = new Stub();
        stub.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("customers/lookup") => (HttpStatusCode.OK, """{"customer":{"id":7}}"""),
            var p when p.Contains("subscriptions/55.json") => (HttpStatusCode.OK, Sub(55, 7, "canceled")),
            _ => (HttpStatusCode.InternalServerError, "{}")
        };

        var result = await Build(stub).CancelAsync(Caller, 55, CancellationToken.None);

        Assert.Equal("canceled", result.State);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Create_customer_failure_is_settled_by_reading_the_customer_again()
    {
        var stub = new Stub();
        var lookups = 0;
        stub.Respond = r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("products.json") => (HttpStatusCode.OK, Plans),
            var p when p.Contains("customers/lookup") => ++lookups == 1 ? (HttpStatusCode.NotFound, "{}") : (HttpStatusCode.OK, """{"customer":{"id":7}}"""),
            var p when p.EndsWith("customers.json") => (HttpStatusCode.UnprocessableEntity, """{"errors":{"reference":["taken"]}}"""),
            var p when p.EndsWith("subscriptions.json") && r.Method == HttpMethod.Get => (HttpStatusCode.OK, "[" + Sub(11, 7, "active") + "]"),
            _ => (HttpStatusCode.InternalServerError, "{}")
        };

        var result = await Build(stub).SubscribeAsync(Caller, "basic-plan", CancellationToken.None);

        Assert.Equal(11, result.Id);
    }

    [Fact]
    public void Names_are_derived_from_the_email()
    {
        Assert.Equal(("Jane", "Doe"), MaxioSubscriptionService.DeriveNames(Caller));
    }
}
