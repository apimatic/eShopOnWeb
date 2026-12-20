using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

public abstract class SubscriptionApiTestBase
{
    protected const string PlanHandle = "eshop-pro";
    protected const int CustomerId = 123;
    protected const int SubscriptionId = 456;

    protected static WebApplicationFactory<Program> CreateFactory(MaxioStubHandler handler)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                var options = new MaxioAdvancedBillingClientOptions
                {
                    Environment = ServerEnvironment.Us,
                    BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" }
                };
                options.Server.Production.Us.Site = "test-site";

                services.AddSingleton(new MaxioAdvancedBillingClient(new HttpClient(handler), options));
            });
        });
    }

    public static StringContent Json(string json) =>
        new(json, Encoding.UTF8, "application/json");

    protected static string CustomerJson() =>
        "{\"customer\":{\"id\":" + CustomerId
        + ",\"reference\":\"customer-reference\",\"email\":\"demouser@microsoft.com\"}}";

    protected static string SubscriptionJson(string reference) =>
        "{\"subscription\":{\"id\":" + SubscriptionId
        + ",\"reference\":\"" + reference
        + "\",\"state\":\"active\",\"product_price_in_cents\":29900"
        + ",\"current_period_ends_at\":\"2026-12-28T00:00:00Z\""
        + ",\"product\":{\"handle\":\"" + PlanHandle + "\",\"name\":\"Pro Plan\"}}}";

    protected static string ProductsJson() =>
        "[{\"product\":{\"handle\":\"" + PlanHandle
        + "\",\"name\":\"Pro Plan\",\"description\":\"Pro\",\"price_in_cents\":29900"
        + ",\"product_price_point_id\":789,\"product_price_point_handle\":\"pro-default\""
        + ",\"interval\":1,\"interval_unit\":\"month\"}}]";
}

/// <summary>
/// Stub HttpClient handler for the SDK boundary. Bodies are buffered inside SendAsync because
/// the SDK disposes request content after each attempt.
/// </summary>
public sealed class MaxioStubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
    private int _requests;

    public MaxioStubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    public List<HttpRequestMessage> Requests { get; } = new();

    public List<string?> Bodies { get; } = new();

    public string? LastBody => Bodies.Count == 0 ? null : Bodies[^1];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var index = Interlocked.Increment(ref _requests);
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().Result);

        var response = _responder(request, index);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public static bool Is(HttpRequestMessage request, string pathFragment) =>
        request.RequestUri is not null
        && request.RequestUri.AbsolutePath.Contains(pathFragment, StringComparison.OrdinalIgnoreCase);

    public static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Created(string json) =>
        new(HttpStatusCode.Created) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage NotFound() =>
        new(HttpStatusCode.NotFound) { Content = new StringContent("not found", Encoding.UTF8, "text/plain") };
}
