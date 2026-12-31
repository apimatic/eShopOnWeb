using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private readonly List<(HttpMethod Method, Uri Uri)> _requests = new();

    [Theory]
    [InlineData("Maxio:Subdomain", "acme", "https://acme.chargify.com/customers/lookup.json")]
    [InlineData("Maxio:BaseUrl", "http://proxy.test:8080/maxio", "http://proxy.test:8080/maxio/customers/lookup.json")]
    public async Task CallsTheConfiguredAddress(string key, string value, string expected)
    {
        var gateway = CreateGateway(_ => new HttpResponseMessage(HttpStatusCode.NotFound), (key, value));

        Assert.Null(await gateway.FindCustomerAsync("ref", default));

        Assert.Equal(expected, Assert.Single(_requests).Uri.GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Range(1, 200)
            .Select(i => $$$"""{"product":{"id":{{{i}}},"handle":"p{{{i}}}","name":"P","price_in_cents":100}}""")) + "]";
        var gateway = CreateGateway(r => r.RequestUri!.AbsolutePath.EndsWith("products.json") ? Json(fullPage) : Json("""{"site":{"currency":"EUR"}}"""));

        var catalog = await gateway.ListPlansAsync(default);

        Assert.True(catalog.IsTruncated);
        Assert.Equal(10, _requests.Count(r => r.Uri.AbsolutePath.EndsWith("products.json")));
    }

    [Fact]
    public async Task LeavesOutProductsThatCannotBeSubscribedTo()
    {
        var gateway = CreateGateway(r => r.RequestUri!.AbsolutePath.EndsWith("products.json")
            ? Json("""
                [{"product":{"id":1,"handle":"ok","name":"Ok","price_in_cents":100}},
                 {"product":{"id":2,"name":"No handle","price_in_cents":100}},
                 {"product":{"id":3,"handle":"old","name":"Old","price_in_cents":100,"archived_at":"2020-01-01T00:00:00Z"}}]
                """)
            : new HttpResponseMessage(HttpStatusCode.Forbidden));

        var catalog = await gateway.ListPlansAsync(default);

        // The site could not be read, which costs the currency but not the list.
        var plan = Assert.Single(catalog.Plans);
        Assert.Equal("ok", plan.Handle);
        Assert.Null(plan.Currency);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, "{}", BillingFailure.OutcomeUnknown)]
    [InlineData(HttpStatusCode.Created, "<html>", BillingFailure.OutcomeUnknown)]
    [InlineData(HttpStatusCode.BadGateway, "", BillingFailure.OutcomeUnknown)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", BillingFailure.OutcomeUnknown)]
    [InlineData(HttpStatusCode.TooManyRequests, "", BillingFailure.TemporarilyUnavailable)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "<html>", BillingFailure.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, "", BillingFailure.ProviderUnavailable)]
    public async Task SendsACreateOnceAndClassifiesTheAnswer(HttpStatusCode status, string body, BillingFailure expected)
    {
        var gateway = CreateGateway(r => r.Method == HttpMethod.Post ? Json(body, status) : Json("""{"site":{"currency":"EUR"}}"""));

        var ex = await Assert.ThrowsAsync<BillingException>(() => gateway.CreateSubscriptionAsync(1, "gold", "ref", default));

        Assert.Equal(expected, ex.Failure);
        Assert.Single(_requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("""{"errors":["Email is invalid"]}""")]
    [InlineData("""{"errors":{"customer":"Email is invalid"}}""")]
    public async Task RelaysCustomerErrorsInEitherShape(string body)
    {
        var gateway = CreateGateway(_ => Json(body, HttpStatusCode.UnprocessableEntity));

        var ex = await Assert.ThrowsAsync<BillingException>(() =>
            gateway.CreateCustomerAsync(new("ref", "First", "Last", "a@b"), default));

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.Equal("Email is invalid", Assert.Single(ex.Errors));
    }

    [Fact]
    public async Task NeverMistakesAnUnreadableAnswerOrAnotherCustomerForAbsence()
    {
        var unreadable = CreateGateway(_ => Json("{}"));
        await Assert.ThrowsAsync<BillingException>(() => unreadable.FindCustomerAsync("ref", default));

        var other = CreateGateway(_ => Json("""{"customer":{"id":1,"reference":"someone-else"}}"""));
        await Assert.ThrowsAsync<BillingException>(() => other.FindCustomerAsync("ref", default));
    }

    private IBillingGateway CreateGateway(Func<HttpRequestMessage, HttpResponseMessage> respond, params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "family"
        };
        foreach (var (key, value) in settings) values[key] = value;

        var services = new ServiceCollection().AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(_requests, respond));
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IBillingGateway>();
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(List<(HttpMethod, Uri)> requests, Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add((request.Method, request.RequestUri!));
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
