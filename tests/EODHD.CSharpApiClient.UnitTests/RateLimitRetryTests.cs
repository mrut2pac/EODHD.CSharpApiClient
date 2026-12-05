using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using EODHD.CSharpApiClient.DataModel;
using EODHD.CSharpApiClient.Exceptions;
using EODHD.CSharpApiClient.Transport;

using Xunit;

namespace EODHD.CSharpApiClient.UnitTests
{
    /// <summary>
    /// Pins how the client answers HTTP 429 Too Many Requests: it waits the Retry-After the API sends and asks again, up to
    /// <see cref="EodhdClientOptions.MaxRateLimitRetries"/> times, and any other failure is thrown at once.
    /// </summary>
    public class RateLimitRetryTests
    {
        private const string UserInfoJson = "{\"name\":\"test\",\"apiRequests\":5,\"dailyRateLimit\":100000}";

        [Fact]
        public async Task Request_TooManyRequestsThenSuccess_WaitsAndAsksAgain()
        {
            FakeSequenceHttpTransport transport = new FakeSequenceHttpTransport(TooManyRequests(TimeSpan.Zero), Ok(UserInfoJson));
            using EodhdClient client = CreateClient(transport, maxRateLimitRetries: 3);

            UserInfo userInfo = await client.GetUserInfoAsync();

            Assert.Equal(100000, userInfo.DailyRateLimit);
            Assert.Equal(2, transport.Requests);
        }

        [Fact]
        public async Task Request_TooManyRequestsEveryTime_ThrowsAfterTheRetriesWithTheRetryAfter()
        {
            FakeSequenceHttpTransport transport = new FakeSequenceHttpTransport(
                TooManyRequests(TimeSpan.Zero),
                TooManyRequests(TimeSpan.Zero),
                TooManyRequests(TimeSpan.Zero),
                TooManyRequests(TimeSpan.Zero));
            using EodhdClient client = CreateClient(transport, maxRateLimitRetries: 3);

            EodhdHttpException exception = await Assert.ThrowsAsync<EodhdHttpException>(() => client.GetUserInfoAsync());

            Assert.Equal(EodhdErrorCase.TooManyRequests, exception.Code);
            Assert.Equal(TimeSpan.Zero, exception.RetryAfter);
            Assert.Equal(4, transport.Requests);
        }

        [Fact]
        public async Task Request_RetriesTurnedOff_ThrowsTheFirstTooManyRequests()
        {
            FakeSequenceHttpTransport transport = new FakeSequenceHttpTransport(TooManyRequests(TimeSpan.Zero), Ok(UserInfoJson));
            using EodhdClient client = CreateClient(transport, maxRateLimitRetries: 0);

            await Assert.ThrowsAsync<EodhdHttpException>(() => client.GetUserInfoAsync());

            Assert.Equal(1, transport.Requests);
        }

        [Fact]
        public async Task Request_OtherFailure_IsThrownWithoutAskingAgain()
        {
            FakeSequenceHttpTransport transport = new FakeSequenceHttpTransport(
                new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("Forbidden") },
                Ok(UserInfoJson));
            using EodhdClient client = CreateClient(transport, maxRateLimitRetries: 3);

            EodhdHttpException exception = await Assert.ThrowsAsync<EodhdHttpException>(() => client.GetUserInfoAsync());

            Assert.Equal(EodhdErrorCase.Forbidden, exception.Code);
            Assert.Null(exception.RetryAfter);
            Assert.Equal(1, transport.Requests);
        }

        [Fact]
        public async Task Request_RetryAfterOverTheCap_IsThrownAtOnceWithTheRetryAfter()
        {
            FakeSequenceHttpTransport transport = new FakeSequenceHttpTransport(TooManyRequests(TimeSpan.FromHours(1)), Ok(UserInfoJson));
            using EodhdClient client = CreateClient(transport, maxRateLimitRetries: 3);

            EodhdHttpException exception = await Assert.ThrowsAsync<EodhdHttpException>(() => client.GetUserInfoAsync());

            Assert.Equal(TimeSpan.FromHours(1), exception.RetryAfter);
            Assert.Equal(1, transport.Requests);
        }

        [Fact]
        public async Task Request_CanceledWhileWaitingOutTheRetryAfter_IsCanceled()
        {
            FakeSequenceHttpTransport transport = new FakeSequenceHttpTransport(TooManyRequests(TimeSpan.FromSeconds(30)), Ok(UserInfoJson));
            using EodhdClient client = CreateClient(transport, maxRateLimitRetries: 3);
            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetUserInfoAsync(cancellation.Token));

            Assert.Equal(1, transport.Requests);
        }

        [Fact]
        public void Constructor_NegativeMaxRateLimitRetries_Throws()
        {
            EodhdClientOptions options = new EodhdClientOptions { ApiToken = "test", MaxRateLimitRetries = -1 };

            Assert.Throws<ArgumentException>(() => new EodhdClient(options, new FakeSequenceHttpTransport()));
        }

        [Fact]
        public void Constructor_NegativeMaxRateLimitWait_Throws()
        {
            EodhdClientOptions options = new EodhdClientOptions { ApiToken = "test", MaxRateLimitWait = TimeSpan.FromSeconds(-1) };

            Assert.Throws<ArgumentException>(() => new EodhdClient(options, new FakeSequenceHttpTransport()));
        }

        [Theory]
        [InlineData(1000, 2)]
        [InlineData(6000, 4)]
        [InlineData(60000, 32)]
        [InlineData(60, 2)]
        [InlineData(1, 1)]
        public void GetSpreadBucketCapacity_Rate_HoldsTwoTimerTicksOfPermitsAndAtLeastTwo(int requestsPerMinute, int expectedCapacity)
        {
            Assert.Equal(expectedCapacity, EodhdClient.GetSpreadBucketCapacity(requestsPerMinute));
        }

        [Fact]
        public void GetRetryAfter_Delta_IsTheDelta()
        {
            RetryConditionHeaderValue header = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));

            Assert.Equal(TimeSpan.FromSeconds(7), EodhdClient.GetRetryAfter(header, DateTimeOffset.UtcNow));
        }

        [Fact]
        public void GetRetryAfter_Date_IsTheTimeUntilIt()
        {
            DateTimeOffset now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
            RetryConditionHeaderValue header = new RetryConditionHeaderValue(now.AddSeconds(30));

            Assert.Equal(TimeSpan.FromSeconds(30), EodhdClient.GetRetryAfter(header, now));
        }

        [Fact]
        public void GetRetryAfter_DateInThePast_IsZero()
        {
            DateTimeOffset now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
            RetryConditionHeaderValue header = new RetryConditionHeaderValue(now.AddSeconds(-5));

            Assert.Equal(TimeSpan.Zero, EodhdClient.GetRetryAfter(header, now));
        }

        [Fact]
        public void GetRetryAfter_NoHeader_IsNull()
        {
            Assert.Null(EodhdClient.GetRetryAfter(null, DateTimeOffset.UtcNow));
        }

        private static EodhdClient CreateClient(IHttpTransport transport, int maxRateLimitRetries)
        {
            return new EodhdClient(new EodhdClientOptions { ApiToken = "test", MaxRateLimitRetries = maxRateLimitRetries }, transport);
        }

        private static HttpResponseMessage TooManyRequests(TimeSpan retryAfter)
        {
            HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("<html><head><title>429 Too Many Requests</title></head></html>"),
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
            return response;
        }

        private static HttpResponseMessage Ok(string json)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }

        /// <summary>
        /// Answers each request with the next queued response and counts the requests.
        /// </summary>
        private sealed class FakeSequenceHttpTransport : IHttpTransport
        {
            private readonly Queue<HttpResponseMessage> responses;

            public FakeSequenceHttpTransport(params HttpResponseMessage[] responses)
            {
                this.responses = new Queue<HttpResponseMessage>(responses);
            }

            public int Requests { get; private set; }

            public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                ++this.Requests;
                return Task.FromResult(this.responses.Dequeue());
            }

            public void Dispose()
            {
            }
        }
    }
}
