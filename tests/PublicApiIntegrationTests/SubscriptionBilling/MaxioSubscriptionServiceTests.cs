using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecoversAmbiguousCreateResponsesAndReusesTheClaimOnRetry(bool returnMalformedSuccess)
    {
        var services = new ServiceCollection();
        var databaseName = "MaxioSubscriptionServiceTests-" + Guid.NewGuid().ToString("N");
        services.AddLogging();
        services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(databaseName + "-catalog"));
        services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(databaseName + "-identity"));
        services.AddIdentity<ApplicationUser, IdentityRole>()
            .AddEntityFrameworkStores<AppIdentityDbContext>()
            .AddDefaultTokenProviders();

        await using var provider = services.BuildServiceProvider();
        var userManager = provider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            UserName = "subscriber@example.test",
            Email = "subscriber@example.test"
        };
        var creation = await userManager.CreateAsync(user, "Test-Password1!");
        Assert.IsTrue(creation.Succeeded, string.Join(",", creation.Errors));

        var handler = new AmbiguousWriteResponsesHandler(returnMalformedSuccess);
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
        var sdkOptions = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled(),
            BasicAuth = new BasicAuthCredentials { Username = "integration-test-key", Password = "x" },
            Logging = new LoggingOptions
            {
                LoggerFactory = loggerFactory,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false
            }
        };
        sdkOptions.Server.Production.Us.BaseUrl = "https://maxio.test";

        var maxioClient = new MaxioAdvancedBillingClient(httpClient, sdkOptions);
        var service = new MaxioSubscriptionService(
            maxioClient,
            Options.Create(new MaxioBillingSettings { ProductFamilyHandle = "eshop-family" }),
            provider.GetRequiredService<CatalogContext>(),
            userManager,
            provider.GetRequiredService<ILogger<MaxioSubscriptionService>>());
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, user.UserName!)
        ], "test"));
        var request = new SubscribeRequest { ProductHandle = "eshop-pro" };

        var first = await service.SubscribeAsync(
            principal, request, "test-idempotency-key-001", "test-correlation", CancellationToken.None);
        var retry = await service.SubscribeAsync(
            principal, request, "test-idempotency-key-001", "test-correlation", CancellationToken.None);
        var account = await service.GetMySubscriptionsAsync(principal, "test-correlation", CancellationToken.None);

        Assert.IsFalse(first.Pending);
        Assert.AreEqual(2001, first.Subscription!.SubscriptionId);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual(299m, first.Subscription.Price);
        Assert.IsNotNull(first.Subscription.NextBillingDate);
        Assert.AreEqual(2001, retry.Subscription!.SubscriptionId);
        Assert.AreEqual(1, handler.CustomerCreateCount);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
        Assert.AreEqual(1, account.Subscriptions.Count);
        Assert.AreEqual("invoice", handler.SubscriptionPaymentCollectionMethod);
    }

    private sealed class AmbiguousWriteResponsesHandler : HttpMessageHandler
    {
        private readonly bool _returnMalformedSuccess;

        private const string CustomerResponse = """
            {"customer":{"id":1001,"first_name":"subscriber","last_name":"Customer","email":"subscriber@example.test","reference":"__REFERENCE__"}}
            """;

        private const string SubscriptionResponse = """
            {"subscription":{"id":2001,"reference":"__REFERENCE__","state":"active","product_price_in_cents":29900,"currency":"USD","next_assessment_at":"2027-01-25T00:00:00Z","product":{"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
            """;

        private string? _customerReference;
        private string? _subscriptionReference;

        public AmbiguousWriteResponsesHandler(bool returnMalformedSuccess)
        {
            _returnMalformedSuccess = returnMalformedSuccess;
        }

        public int CustomerCreateCount { get; private set; }
        public int SubscriptionCreateCount { get; private set; }
        public string? SubscriptionPaymentCollectionMethod { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK,
                    """[{"product":{"id":10,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}]""");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var reference = ReadReference(request.RequestUri.Query);
                return reference == _customerReference
                    ? Json(HttpStatusCode.OK, CustomerResponse.Replace("__REFERENCE__", reference, StringComparison.Ordinal))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var json = JsonDocument.Parse(body);
                _customerReference = json.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                CustomerCreateCount++;
                if (_returnMalformedSuccess)
                {
                    return Json(HttpStatusCode.Created, "{");
                }

                throw new HttpRequestException("Simulated response loss after the provider stored the customer.");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var json = JsonDocument.Parse(body);
                var subscription = json.RootElement.GetProperty("subscription");
                _subscriptionReference = subscription.GetProperty("reference").GetString();
                SubscriptionPaymentCollectionMethod = subscription.GetProperty("payment_collection_method").GetString();
                SubscriptionCreateCount++;
                if (_returnMalformedSuccess)
                {
                    return Json(HttpStatusCode.Created, "{");
                }

                throw new HttpRequestException("Simulated response loss after the provider stored the subscription.");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var reference = ReadReference(request.RequestUri.Query);
                return reference == _subscriptionReference
                    ? Json(HttpStatusCode.OK, SubscriptionResponse.Replace("__REFERENCE__", reference, StringComparison.Ordinal))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) &&
                path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK,
                    "[" + SubscriptionResponse.Replace("__REFERENCE__", _subscriptionReference, StringComparison.Ordinal) + "]");
            }

            throw new InvalidOperationException($"Unexpected Maxio SDK request: {request.Method} {path}");
        }

        private static string ReadReference(string query)
        {
            const string Prefix = "?reference=";
            return Uri.UnescapeDataString(query.StartsWith(Prefix, StringComparison.Ordinal)
                ? query.Substring(Prefix.Length)
                : query.TrimStart('?'));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
