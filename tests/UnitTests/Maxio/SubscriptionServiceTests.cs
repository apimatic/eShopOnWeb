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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class SubscriptionServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url)> Requests { get; } = new();
        public bool FailCreateSubscriptionConnection { get; set; }
        public bool SubscriptionLookupFindsIt { get; set; }

        private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
            new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.PathAndQuery;
            lock (Requests) Requests.Add((request.Method, url));
            var path = request.RequestUri.AbsolutePath;
            HttpResponseMessage response;
            if (path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                response = Json(HttpStatusCode.OK, """
                    [
                      {"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},
                      {"product":{"handle":"old","name":"Old","archived_at":"2020-01-01T00:00:00Z"}},
                      {"product":{"handle":"card","name":"Card","require_credit_card":true}}
                    ]
                    """);
            }
            else if (path.EndsWith("/customers/lookup.json"))
                response = Json(HttpStatusCode.NotFound, "{}");
            else if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
                response = Json(HttpStatusCode.Created, """{"customer":{"id":7}}""");
            else if (path.EndsWith("/customers/7/subscriptions.json"))
                response = Json(HttpStatusCode.OK, "[]");
            else if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                if (FailCreateSubscriptionConnection)
                    throw new HttpRequestException("connection reset");
                response = Json(HttpStatusCode.Created,
                    """{"subscription":{"id":99,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-01T00:00:00Z","product":{"handle":"pro","name":"Pro"}}}""");
            }
            else if (path.EndsWith("/subscriptions/lookup.json"))
            {
                response = SubscriptionLookupFindsIt
                    ? Json(HttpStatusCode.OK, """{"subscription":{"id":99,"state":"active","product":{"handle":"pro","name":"Pro"}}}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
            }
            else
                response = Json(HttpStatusCode.NotFound, "{}");
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static SubscriptionService NewService(StubHandler handler, string dbName)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
        });
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName).Options);
        var store = Substitute.For<IUserStore<ApplicationUser>>();
        var users = Substitute.For<UserManager<ApplicationUser>>(store, null, null, null, null, null, null, null, null);
        users.FindByNameAsync("shopper@example.com").Returns(new ApplicationUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "shopper@example.com",
            NormalizedUserName = "SHOPPER@EXAMPLE.COM",
            Email = "shopper@example.com",
        });
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" };
        return new SubscriptionService(client, settings, db, users, NullLogger<SubscriptionService>.Instance);
    }

    private static int CreateSubscriptionPosts(StubHandler h) =>
        h.Requests.Count(r => r.Method == HttpMethod.Post && r.Url.StartsWith("/subscriptions.json"));

    [Fact]
    public async Task ListPlans_OffersOnlyActivePlansThatNeedNoCard()
    {
        var service = NewService(new StubHandler(), Guid.NewGuid().ToString());

        var plans = await service.ListPlansAsync(CancellationToken.None);

        Assert.Equal(new[] { "pro" }, plans.Plans.Select(p => p.Handle));
        Assert.False(plans.Truncated);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var handler = new StubHandler();
        var service = NewService(handler, Guid.NewGuid().ToString());

        var ex = await Assert.ThrowsAsync<SubscriptionException>(
            () => service.SubscribeAsync("shopper@example.com", "old", CancellationToken.None));

        Assert.Equal(404, ex.StatusCode);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_Twice_SendsOneWriteAndRefusesTheSecond()
    {
        var handler = new StubHandler();
        var db = Guid.NewGuid().ToString();
        var first = NewService(handler, db);
        var second = NewService(handler, db); // a second request: its own scope and context, same store

        var created = await first.SubscribeAsync("shopper@example.com", "pro", CancellationToken.None);
        await Assert.ThrowsAsync<DuplicateException>(
            () => second.SubscribeAsync("shopper@example.com", "pro", CancellationToken.None));

        Assert.Equal("active", created.State);
        Assert.Equal(1, CreateSubscriptionPosts(handler));
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Url.StartsWith("/customers.json")));
    }

    [Fact]
    public async Task Subscribe_ConnectionFailsOnWrite_ReReadsByReferenceAndSettlesTheOutcome()
    {
        var handler = new StubHandler { FailCreateSubscriptionConnection = true, SubscriptionLookupFindsIt = true };
        var service = NewService(handler, Guid.NewGuid().ToString());

        var result = await service.SubscribeAsync("shopper@example.com", "pro", CancellationToken.None);

        Assert.Equal(99, result.Id);
        Assert.Equal(1, CreateSubscriptionPosts(handler)); // never resent
        Assert.Contains(handler.Requests, r => r.Url.StartsWith("/subscriptions/lookup.json?reference=eshop-sub-"));
    }

    [Fact]
    public async Task Subscribe_ConnectionFailsAndNothingFound_ReportsUnknownNotFailure()
    {
        var handler = new StubHandler { FailCreateSubscriptionConnection = true };
        var service = NewService(handler, Guid.NewGuid().ToString());

        var ex = await Assert.ThrowsAsync<SubscriptionException>(
            () => service.SubscribeAsync("shopper@example.com", "pro", CancellationToken.None));

        Assert.Equal(503, ex.StatusCode);
        Assert.Contains("not yet known", ex.Message);
        Assert.Equal(1, CreateSubscriptionPosts(handler));
    }
}
