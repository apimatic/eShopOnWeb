using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Best-effort cleanup of test subscriptions in the Maxio sandbox, using the spec's
/// purge endpoint (POST /subscriptions/{id}/purge.json — available for sites in test
/// mode) with cascade to the customer record. Failures are swallowed so cleanup never
/// fails a test.
/// </summary>
internal static class MaxioSandboxCleanup
{
    public static async Task PurgeAsync(SubscriptionDto subscription)
    {
        try
        {
            if (subscription.Reference is null ||
                !subscription.Reference.StartsWith("eshop-sub-", StringComparison.Ordinal) ||
                subscription.Reference.Length < "eshop-sub-".Length + 36)
            {
                return;
            }

            // reference = eshop-sub-{36-char identity user id}-{plan handle}
            var userId = subscription.Reference.Substring("eshop-sub-".Length, 36);

            using var http = new HttpClient
            {
                BaseAddress = new Uri($"https://{MaxioLiveTestGate.Subdomain}.chargify.com/"),
                Timeout = TimeSpan.FromSeconds(30)
            };
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{MaxioLiveTestGate.ApiKey}:x"));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);

            var lookup = await http.GetAsync($"customers/lookup.json?reference={Uri.EscapeDataString($"eshop-cust-{userId}")}");
            if (!lookup.IsSuccessStatusCode)
            {
                return;
            }

            using var lookupDoc = JsonDocument.Parse(await lookup.Content.ReadAsStringAsync());
            if (!lookupDoc.RootElement.TryGetProperty("customer", out var customer) ||
                !customer.TryGetProperty("id", out var customerIdElement))
            {
                return;
            }

            var customerId = customerIdElement.GetInt64();
            await http.PostAsync(
                $"subscriptions/{subscription.Id}/purge.json?ack={customerId}&cascade[]=customer&cascade[]=payment_profile",
                content: null);
        }
        catch
        {
            // Best-effort: never fail the test because cleanup did not work.
        }
    }
}