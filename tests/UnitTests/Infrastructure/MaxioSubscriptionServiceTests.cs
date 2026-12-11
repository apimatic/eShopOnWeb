using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioSubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, Uri Uri)> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add((request.Method, request.RequestUri!));
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string ProductJson = "{\"product\":{\"id\":1,\"handle\":\"plan-a\",\"name\":\"Plan A\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}";
    private const string SubscriptionJson = "{\"subscription\":{\"id\":99,\"state\":\"active\",\"product_price_in_cents\":2900,\"next_assessment_at\":\"2030-01-01T00:00:00Z\",\"product\":{\"id\":1,\"handle\":\"plan-a\",\"name\":\"Plan A\",\"price_in_cents\":2900}}}";

    /// <summary>Fake Maxio: plans, customer lookup/create, subscription create/find.</summary>
    private sealed class FakeMaxio
    {
        public volatile bool CustomerExists;
        public volatile bool SubscriptionExists;
        public bool FailSubscriptionCreateWithConnectionError;
        public bool WriteLandsDespiteFailure = true;
        public int SubscriptionPosts;
        public int CustomerPosts;

        public HttpResponseMessage Handle(HttpRequestMessage r)
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
                return Json(HttpStatusCode.OK, "[" + ProductJson + "]");
            if (path.EndsWith("/customers/lookup.json"))
                return CustomerExists ? Json(HttpStatusCode.OK, "{\"customer\":{\"id\":10}}") : Json(HttpStatusCode.NotFound, "{}");
            if (path.EndsWith("/customers.json") && r.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerPosts);
                CustomerExists = true;
                return Json(HttpStatusCode.Created, "{\"customer\":{\"id\":10}}");
            }
            if (path.EndsWith("/subscriptions/lookup.json") || path.EndsWith("/subscriptions/find.json"))
                return SubscriptionExists ? Json(HttpStatusCode.OK, SubscriptionJson) : Json(HttpStatusCode.NotFound, "{}");
            if (path.EndsWith("/subscriptions/99.json") && r.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, SubscriptionJson);
            if (path.EndsWith("/subscriptions.json") && r.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionPosts);
                if (FailSubscriptionCreateWithConnectionError)
                {
                    SubscriptionExists = WriteLandsDespiteFailure;
                    throw new HttpRequestException("connection reset");
                }
                SubscriptionExists = true;
                return Json(HttpStatusCode.Created, SubscriptionJson);
            }
            return Json(HttpStatusCode.NotFound, "{}");
        }
    }

    private static ServiceProvider Build(StubHandler handler, Dictionary<string, string?> config)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        var dbName = Guid.NewGuid().ToString();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddMaxioSubscriptions(configuration);
        services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private static ISubscriptionService Svc(ServiceProvider sp) =>
        sp.CreateScope().ServiceProvider.GetRequiredService<ISubscriptionService>();

    private static Dictionary<string, string?> ValidConfig() => new()
    {
        ["Maxio:ApiKey"] = "test-placeholder",
        ["Maxio:Subdomain"] = "my-site",
        ["Maxio:ProductFamilyHandle"] = "my-family"
    };

    [Fact]
    public async Task ListPlans_UsesConfiguredFamilyAndSubdomain()
    {
        var handler = new StubHandler(new FakeMaxio().Handle);
        using var sp = Build(handler, ValidConfig());

        var plans = await Svc(sp).ListPlansAsync(CancellationToken.None);

        var plan = Assert.Single(plans.Plans);
        Assert.Equal("plan-a", plan.Handle);
        Assert.Equal(29m, plan.Price);
        Assert.False(plans.Truncated);
        var uri = handler.Requests.First().Uri;
        Assert.Equal("my-site.chargify.com", uri.Host);
        Assert.Contains("handle:my-family", Uri.UnescapeDataString(uri.AbsolutePath));
    }

    [Fact]
    public async Task BaseUrl_WhenSet_IsUsedVerbatim()
    {
        var config = ValidConfig();
        config["Maxio:BaseUrl"] = "https://maxio.example.test";
        var handler = new StubHandler(new FakeMaxio().Handle);
        using var sp = Build(handler, config);

        await Svc(sp).ListPlansAsync(CancellationToken.None);

        Assert.Equal("maxio.example.test", handler.Requests.First().Uri.Host);
    }

    [Theory]
    [InlineData("Maxio:ApiKey")]
    [InlineData("Maxio:Subdomain")]
    [InlineData("Maxio:ProductFamilyHandle")]
    public void MissingRequiredSetting_FailsOptionsValidation(string key)
    {
        var config = ValidConfig();
        config[key] = "  ";
        Environment.SetEnvironmentVariable("MAXIO_API_KEY", null);
        Environment.SetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN", null);
        Environment.SetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY", null);
        using var sp = Build(new StubHandler(new FakeMaxio().Handle), config);

        // ValidateOnStart runs this at host start; resolving the options is the same check.
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<MaxioSettings>>().Value);
    }

    [Fact]
    public async Task Subscribe_Twice_CreatesOneCustomerAndOneSubscription()
    {
        var fake = new FakeMaxio();
        using var sp = Build(new StubHandler(fake.Handle), ValidConfig());

        var first = await Svc(sp).SubscribeAsync("a@b.com", "plan-a", CancellationToken.None);
        var second = await Svc(sp).SubscribeAsync("a@b.com", "plan-a", CancellationToken.None);

        Assert.Equal(99, first.SubscriptionId);
        Assert.Equal("active", first.State);
        Assert.Equal(29m, first.Price);
        Assert.NotNull(first.NextBillingDate);
        Assert.Equal(first, second);
        Assert.Equal(1, fake.CustomerPosts);
        Assert.Equal(1, fake.SubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var fake = new FakeMaxio();
        using var sp = Build(new StubHandler(fake.Handle), ValidConfig());

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() =>
            Svc(sp).SubscribeAsync("a@b.com", "not-offered", CancellationToken.None));

        Assert.Equal(400, ex.StatusCode);
        Assert.Equal(0, fake.CustomerPosts + fake.SubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureAfterWriteLanded_IsSettledByReReadWithOurReference()
    {
        var fake = new FakeMaxio { FailSubscriptionCreateWithConnectionError = true };
        var handler = new StubHandler(fake.Handle);
        using var sp = Build(handler, ValidConfig());

        var result = await Svc(sp).SubscribeAsync("a@b.com", "plan-a", CancellationToken.None);

        Assert.Equal(99, result.SubscriptionId);   // settled, not reported as a failure
        Assert.Equal(1, fake.SubscriptionPosts);   // the POST was not resent
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.Contains("/subscriptions/"));
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureAndNothingFound_IsUnknownOutcomeAndKeepsClaim()
    {
        var fake = new FakeMaxio { FailSubscriptionCreateWithConnectionError = true, WriteLandsDespiteFailure = false };
        using var sp = Build(new StubHandler(fake.Handle), ValidConfig());

        var ex = await Assert.ThrowsAsync<SubscriptionException>(() =>
            Svc(sp).SubscribeAsync("a@b.com", "plan-a", CancellationToken.None));
        Assert.Equal(503, ex.StatusCode);

        // a second attempt must not create a second subscription while the claim is unsettled
        await Assert.ThrowsAsync<DuplicateException>(() =>
            Svc(sp).SubscribeAsync("a@b.com", "plan-a", CancellationToken.None));
        Assert.Equal(1, fake.SubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_ConcurrentCallers_OnlyOneReachesMaxio()
    {
        var fake = new FakeMaxio();
        using var sp = Build(new StubHandler(fake.Handle), ValidConfig());

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            try { return await Svc(sp).SubscribeAsync("a@b.com", "plan-a", CancellationToken.None); }
            catch (DuplicateException) { return null; }
        }));

        Assert.Equal(1, fake.SubscriptionPosts);
        Assert.Equal(1, fake.CustomerPosts);
        Assert.NotEmpty(results.Where(r => r is not null));
    }

    [Fact]
    public async Task GetSubscriptions_WithoutLocalRow_RebuildsFromMaxioByUserReference()
    {
        var fake = new FakeMaxio { CustomerExists = true };
        using var sp = Build(new StubHandler(r =>
            r.RequestUri!.AbsolutePath.EndsWith("/customers/10/subscriptions.json")
                ? Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]")
                : fake.Handle(r)), ValidConfig());

        var list = await Svc(sp).GetSubscriptionsAsync("a@b.com", CancellationToken.None);

        Assert.Equal(99, Assert.Single(list).SubscriptionId);
    }
}
