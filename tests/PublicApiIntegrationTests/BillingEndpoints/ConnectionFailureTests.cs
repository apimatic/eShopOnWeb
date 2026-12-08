using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// A write whose connection drops after the request left. Reads go to the real sandbox; only the transport of
/// writes is failed, so the real state in Maxio is what the app must settle against.
/// </summary>
[TestClass]
public class ConnectionFailureTests
{
    private sealed class DropWrites : DelegatingHandler
    {
        public int WritesSent;

        public DropWrites() : base(new HttpClientHandler()) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get) return await base.SendAsync(request, ct);
            Interlocked.Increment(ref WritesSent);
            throw new HttpRequestException("connection reset after the request was sent");
        }
    }

    private static (BillingService Billing, MaxioGateway Gateway, DropWrites Handler, IServiceScope Scope) Build()
    {
        var scope = ProgramTest.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
            Environment = string.Equals(settings.Environment, "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us,
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(15),
        };
        if (options.Environment == ServerEnvironment.Us)
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
        }
        var handler = new DropWrites();
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var gateway = new MaxioGateway(client, NullLogger<MaxioGateway>.Instance);
        var billing = new BillingService(gateway, new MaxioClaimStore(sp.GetRequiredService<CatalogContext>()),
            sp.GetRequiredService<CatalogContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(), NullLogger<BillingService>.Instance);
        return (billing, gateway, handler, scope);
    }

    [TestMethod]
    public async Task Subscribe_WhoseFirstWriteDrops_IsAnUnknownOutcome_ThatALaterAttemptCanSettle()
    {
        var name = $"shopper{Guid.NewGuid():N}"[..14] + "@example.com";
        var (billing, _, handler, scope) = Build();
        using var _s = scope;
        var plans = await billing.ListPlans(CancellationToken.None);
        var handle = plans.Plans.First(p => p.PriceInCents > 0 && p.Brand != null).Handle;

        var ex = await Assert.ThrowsExceptionAsync<MaxioFailure>(() => billing.Subscribe(name, handle, CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
        Assert.IsTrue(ex.OutcomeUnknown, "the customer may exist in Maxio: the outcome is unknown, not failed");
        Assert.AreEqual(1, handler.WritesSent, "the SDK must not resend a write");

        var claims = scope.ServiceProvider.GetRequiredService<CatalogContext>().MaxioClaims.AsNoTracking().ToList();
        Assert.AreEqual("Unknown", claims.Single(c => c.Key == $"cust:{name}").Status);

        // the real app (a working transport) settles it: the stale "unknown" claim does not refuse the shopper forever
        var shopper = ProgramTest.NewClient;
        shopper.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(name, Array.Empty<string>()));
        var again = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        Assert.AreEqual(System.Net.HttpStatusCode.Created, again.StatusCode, await again.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Claims_SecondClaimForTheSameKeyIsRefused()
    {
        using var scope = ProgramTest.Services.CreateScope();
        var store = new MaxioClaimStore(scope.ServiceProvider.GetRequiredService<CatalogContext>());
        var key = "test:" + Guid.NewGuid().ToString("N");
        Assert.IsTrue(await store.TryClaim(key, CancellationToken.None));
        using var scope2 = ProgramTest.Services.CreateScope();
        var other = new MaxioClaimStore(scope2.ServiceProvider.GetRequiredService<CatalogContext>());
        Assert.IsFalse(await other.TryClaim(key, CancellationToken.None), "the store refuses the second claim");
        await store.Release(key, CancellationToken.None);
        Assert.IsTrue(await other.TryClaim(key, CancellationToken.None), "a released claim can be taken again");
    }

    [TestMethod]
    public async Task Pause_WhoseWriteDropsBeforeItLands_ReportsItDidNotTakeEffect_AndSendsTheWriteOnce()
    {
        var name = $"shopper{Guid.NewGuid():N}"[..14] + "@example.com";
        var shopper = ProgramTest.NewClient;
        shopper.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(name, Array.Empty<string>()));

        // a real subscription on a real plan
        var plans = await shopper.GetFromJsonAsync<System.Text.Json.JsonElement>("api/plans");
        string? handle = null;
        foreach (var p in plans.GetProperty("plans").EnumerateArray())
        {
            if (p.GetProperty("brand").ValueKind == System.Text.Json.JsonValueKind.Object && p.GetProperty("priceInCents").GetInt64() > 0)
            { handle = p.GetProperty("handle").GetString(); break; }
        }
        Assert.IsNotNull(handle);
        var created = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("subscriptionId").GetInt32();

        var (billing, _, handler, scope) = Build();
        using var _s = scope;
        var ex = await Assert.ThrowsExceptionAsync<MaxioFailure>(() => billing.Pause(name, id, CancellationToken.None));
        Assert.AreEqual(502, ex.StatusCode);
        Assert.IsFalse(ex.OutcomeUnknown, "the state was re-read, so the outcome is settled");
        StringAssert.Contains(ex.Message, "did not take effect");
        Assert.AreEqual(1, handler.WritesSent, "the SDK must not resend a write");

        // nothing changed in Maxio
        var now = await shopper.GetFromJsonAsync<System.Text.Json.JsonElement>($"api/subscriptions/{id}");
        Assert.AreEqual("active", now.GetProperty("state").GetString());
    }
}
