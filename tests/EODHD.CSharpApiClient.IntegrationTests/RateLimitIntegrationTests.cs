using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using EODHD.CSharpApiClient.DataModel;
using EODHD.CSharpApiClient.Exceptions;

using Xunit;
using Xunit.Abstractions;

namespace EODHD.CSharpApiClient.IntegrationTests
{
    /// <summary>
    /// Runs the rate-limit tests on their own, after every other integration test, so no other request on the same token
    /// lands inside the minute they measure.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class RateLimitTestGroup
    {
        public const string Name = "RateLimit";
    }

    /// <summary>
    /// Checks the client's pacing and its 429 handling against EODHD's live limit of 1,000 HTTP requests a minute per account.
    /// They take minutes and spend about 2,200 API calls, so they run only when <c>EODHD_RATE_LIMIT_TESTS=1</c> is set, and
    /// nothing else may use the same token while they run: the limit is per account, so another caller distorts the count.
    /// </summary>
    [Collection(RateLimitTestGroup.Name)]
    [Trait("Category", "RateLimit")]
    public class RateLimitIntegrationTests : IntegrationTestBase
    {
        private const int AccountRequestsPerMinute = 1000;
        private const int OverLimitRequestCap = 1200;
        private const int RecoveryRequests = 20;

        // A one-day, one-symbol EOD request costs 1 API call.
        private static readonly DateTime RequestDay = new DateTime(2024, 1, 2);

        private readonly ITestOutputHelper output;

        public RateLimitIntegrationTests(ITestOutputHelper output)
        {
            this.output = output;
        }

        [SkippableFact]
        public async Task PacedJustUnderTheLimit_GetsNoTooManyRequests()
        {
            this.SkipIfRateLimitTestsOff();

            // Let any earlier burst on this account age out of the minute window before measuring.
            await Task.Delay(TimeSpan.FromSeconds(65));

            int requests = AccountRequestsPerMinute - 1;
            EodhdClientOptions options = new EodhdClientOptions
            {
                ApiToken = this.ApiToken,
                MaxRequestsPerMinute = requests,
                MaxRateLimitRetries = 0,
            };
            using EodhdClient client = new EodhdClient(options);

            int tooManyRequests = 0;
            Stopwatch stopwatch = Stopwatch.StartNew();
            await Parallel.ForEachAsync(
                Enumerable.Range(0, requests),
                new ParallelOptions { MaxDegreeOfParallelism = 20 },
                async (_, ct) =>
                {
                    try
                    {
                        await SendOneCallRequestAsync(client, ct);
                    }
                    catch(EodhdHttpException ex) when(ex.Code == EodhdErrorCase.TooManyRequests)
                    {
                        Interlocked.Increment(ref tooManyRequests);
                    }
                });
            stopwatch.Stop();

            this.output.WriteLine($"{requests} requests in {stopwatch.Elapsed.TotalSeconds:F1} s, {tooManyRequests} got 429.");
            Assert.Equal(0, tooManyRequests);
            Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(50), $"Took {stopwatch.Elapsed}; the requests were not spread over the minute.");
        }

        [SkippableFact]
        public async Task BurstOverTheLimit_GetsTooManyRequests_AndPacedRequestsThenRecover()
        {
            this.SkipIfRateLimitTestsOff();

            // Let any earlier requests on this account age out of the minute window, so the test order does not matter.
            await Task.Delay(TimeSpan.FromSeconds(65));

            EodhdHttpException tooManyRequests = null;
            int sent = 0;
            EodhdClientOptions burstOptions = new EodhdClientOptions
            {
                ApiToken = this.ApiToken,
                MaxRateLimitRetries = 0,
            };
            using(EodhdClient burstClient = new EodhdClient(burstOptions))
            using(CancellationTokenSource stop = new CancellationTokenSource())
            {
                try
                {
                    await Parallel.ForEachAsync(
                        Enumerable.Range(0, OverLimitRequestCap),
                        new ParallelOptions { MaxDegreeOfParallelism = 50, CancellationToken = stop.Token },
                        async (_, ct) =>
                        {
                            Interlocked.Increment(ref sent);
                            try
                            {
                                await SendOneCallRequestAsync(burstClient, ct);
                            }
                            catch(EodhdHttpException ex) when(ex.Code == EodhdErrorCase.TooManyRequests)
                            {
                                Interlocked.CompareExchange(ref tooManyRequests, ex, null);
                                stop.Cancel();
                            }
                            catch(OperationCanceledException) when(ct.IsCancellationRequested)
                            {
                                // a request in flight when the burst stopped; any other failure still fails the test
                            }
                        });
                }
                catch(OperationCanceledException) when(stop.IsCancellationRequested)
                {
                }
            }

            this.output.WriteLine($"Burst: {sent} requests sent, 429 seen: {tooManyRequests != null}, Retry-After: {tooManyRequests?.RetryAfter}.");
            // EODHD's 429 can come without a Retry-After header, so only the 429 itself is required; the client then backs off on its own.
            Assert.NotNull(tooManyRequests);

            EodhdClientOptions pacedOptions = new EodhdClientOptions
            {
                ApiToken = this.ApiToken,
                MaxRequestsPerMinute = AccountRequestsPerMinute - 1,
            };
            using EodhdClient pacedClient = new EodhdClient(pacedOptions);
            Stopwatch stopwatch = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, RecoveryRequests).Select(_ => SendOneCallRequestAsync(pacedClient, CancellationToken.None)));
            this.output.WriteLine($"Recovery: {RecoveryRequests} paced requests succeeded in {stopwatch.Elapsed.TotalSeconds:F1} s.");
        }

        private void SkipIfRateLimitTestsOff()
        {
            this.SkipIfNoApiKey();
            Skip.IfNot(
                Environment.GetEnvironmentVariable("EODHD_RATE_LIMIT_TESTS") == "1",
                "EODHD_RATE_LIMIT_TESTS=1 not set; the rate-limit tests take minutes and spend about 2,200 API calls.");
        }

        private static Task<List<HistoricalStockPrice>> SendOneCallRequestAsync(EodhdClient client, CancellationToken ct)
        {
            return client.GetEndOfDayHistoricalStockPricesAsync("AAPL.US", RequestDay, RequestDay, EndOfDayPeriod.Daily, ct: ct);
        }
    }
}
