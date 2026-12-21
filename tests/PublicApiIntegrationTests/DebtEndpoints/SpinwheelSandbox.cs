using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SpinwheelApi;
using SpinwheelApi.Models;
using SpinwheelApi.Requests.Connect;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// Real Spinwheel sandbox fixtures. Nothing here is stubbed: the user is created in the sandbox through the SDK.
/// </summary>
public static class SpinwheelSandbox
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _userId;

    public static void RequireKey()
    {
        if (ProgramTest.SpinwheelApiKey is null)
        {
            Assert.Inconclusive("No Spinwheel sandbox key is configured (user-secrets Spinwheel:ApiKey or Spinwheel__ApiKey).");
        }
    }

    /// <summary>
    /// A sandbox Spinwheel user for this test run, started with Connect - SMS on a reserved fictional
    /// 555-01xx number (no real phone receives the code). Spinwheel answers GetUser for it; it has no
    /// Debt Profile, so it holds no debts.
    /// </summary>
    public static async Task<string> UserIdAsync()
    {
        RequireKey();
        await Gate.WaitAsync();
        try
        {
            if (_userId is not null) return _userId;

            var client = new SpinwheelApiClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
                new SpinwheelApiClientOptions { BearerAuth = ProgramTest.SpinwheelApiKey });
            var phone = $"+1202555{Random.Shared.Next(100, 200):0000}";
            var response = await client.Connect.ConnectWithSms(new ConnectWithSmsRequest
            {
                Body = new ConnectSmsRequest
                {
                    PhoneNumber = phone,
                    DateOfBirth = "1967-06-08",
                    ExtUserId = Guid.NewGuid().ToString(),
                    Audit = new AuditRequest { ConsentTimestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") },
                },
            });
            _userId = response.Data.UserId;
            return _userId;
        }
        finally
        {
            Gate.Release();
        }
    }

    public static string NewShopper() => $"debt-shopper-{Guid.NewGuid():N}@example.test";
}
