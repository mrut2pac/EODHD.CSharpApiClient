using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace EODHD.CSharpApiClient
{
    /// <summary>
    /// Client-side leaky-bucket rate limiter. Hands out up to a fixed number of request permits per
    /// minute, refilling continuously so bursts are smoothed without exceeding the configured rate.
    /// The bucket holds at most <see cref="MaxAvailableRequests"/> permits: a full minute's allowance by default, or fewer to
    /// spread the requests evenly over the minute. Callers await <see cref="GateRequestAsync(CancellationToken)"/> before each request.
    /// <para>
    /// Base algorithm adapted from the IQFeed.CSharpApiClient leaky-bucket rate limiter
    /// (https://github.com/mathpaquette/IQFeed.CSharpApiClient).
    /// </para>
    /// </summary>
    public sealed class RequestRateLimiter : IDisposable
    {
        private readonly SemaphoreSlim requestGateSemaphore;
        private readonly CancellationTokenSource stopTokenSource = new CancellationTokenSource();
        private readonly Task leakyBucketRefillTask;

        private int disposed;
        private volatile bool started;

        /// <summary>
        /// Initialises a new rate limiter.
        /// </summary>
        /// <param name="requestsPerMinute">Maximum number of requests permitted per minute. Must be positive.</param>
        /// <param name="availableRequests">
        /// Initial number of permits available before refilling begins. Defaults (-1) to
        /// <paramref name="requestsPerMinute"/> — a full bucket.
        /// </param>
        public RequestRateLimiter(int requestsPerMinute, int availableRequests = -1)
            : this(requestsPerMinute, availableRequests, requestsPerMinute > 0 ? requestsPerMinute : 1, TimeSpan.FromMinutes(1))
        {
        }

        /// <summary>
        /// Initialises a new rate limiter whose bucket holds at most <paramref name="maxAvailableRequests"/> permits; the first refill
        /// comes after the initial permits' share of the minute. A small capacity spreads the requests evenly over the minute, but keep
        /// it above the permits one refill pass brings: the refill runs on the system timer (about 15.6 ms on Windows), and a full
        /// bucket drops the permits a late pass brings, so a capacity of 1 at a short interval falls short of the configured rate.
        /// </summary>
        /// <param name="requestsPerMinute">Maximum number of requests permitted per minute. Must be positive.</param>
        /// <param name="availableRequests">
        /// Initial number of permits available before refilling begins, at most <paramref name="maxAvailableRequests"/>. A negative
        /// value fills the bucket.
        /// </param>
        /// <param name="maxAvailableRequests">Permits the bucket holds when full, from 1 to <paramref name="requestsPerMinute"/>.</param>
        public RequestRateLimiter(int requestsPerMinute, int availableRequests, int maxAvailableRequests)
            : this(requestsPerMinute, availableRequests, maxAvailableRequests, null)
        {
        }

        private RequestRateLimiter(int requestsPerMinute, int availableRequests, int maxAvailableRequests, TimeSpan? firstRefillDelay)
        {
            if(requestsPerMinute <= 0)
            {
                throw new ArgumentException("Value must be positive.", nameof(requestsPerMinute));
            }

            if(maxAvailableRequests < 1 || maxAvailableRequests > requestsPerMinute)
            {
                throw new ArgumentOutOfRangeException(nameof(maxAvailableRequests), maxAvailableRequests, "Value must be from 1 to requestsPerMinute.");
            }

            if(availableRequests < 0)
            {
                availableRequests = maxAvailableRequests;
            }

            if(availableRequests > maxAvailableRequests)
            {
                throw new ArgumentOutOfRangeException(nameof(availableRequests), availableRequests, "Value must not exceed maxAvailableRequests.");
            }

            this.IntervalPerRequest = TimeSpan.FromTicks(TimeSpan.FromMinutes(1).Ticks / requestsPerMinute);
            this.RequestsPerMinute = requestsPerMinute;
            this.MaxAvailableRequests = maxAvailableRequests;
            this.requestGateSemaphore = new SemaphoreSlim(availableRequests, maxAvailableRequests);
            this.leakyBucketRefillTask = this.StartLeakyBucketRefill(
                this.IntervalPerRequest,
                maxAvailableRequests,
                firstRefillDelay ?? GetFirstRefillDelay(availableRequests, requestsPerMinute));
        }

        /// <summary>
        /// Gets the maximum number of requests permitted per minute.
        /// </summary>
        public int RequestsPerMinute { get; }

        /// <summary>
        /// Gets the number of permits the bucket holds when full.
        /// </summary>
        public int MaxAvailableRequests { get; }

        /// <summary>
        /// Gets the interval between successive permit refills.
        /// </summary>
        public TimeSpan IntervalPerRequest { get; }

        /// <summary>
        /// Gets the number of request permits currently available.
        /// </summary>
        public int AvailableRequests => this.requestGateSemaphore.CurrentCount;

        /// <summary>
        /// Gets a value indicating whether the background refill loop is still running.
        /// </summary>
        public bool IsRunning => !this.leakyBucketRefillTask.IsCompleted;

        /// <summary>
        /// Awaits a request permit, blocking asynchronously until one is available.
        /// </summary>
        /// <returns>A task that completes once a permit has been acquired.</returns>
        public Task GateRequestAsync()
        {
            return this.GateRequestAsync(CancellationToken.None);
        }

        /// <summary>
        /// Awaits a request permit, blocking asynchronously until one is available or <paramref name="ct"/> is canceled.
        /// </summary>
        /// <param name="ct">Token that cancels the wait.</param>
        /// <returns>A task that completes once a permit has been acquired.</returns>
        /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled before a permit came.</exception>
        public Task GateRequestAsync(CancellationToken ct)
        {
            this.started = true;
            return this.requestGateSemaphore.WaitAsync(ct);
        }

        /// <summary>
        /// Stops the refill loop and releases resources. Returns promptly: the loop's pending delay is canceled rather than waited out.
        /// </summary>
        public void Dispose()
        {
            if(Interlocked.Exchange(ref this.disposed, 1) == 1)
            {
                return;
            }

            this.stopTokenSource.Cancel();
            this.leakyBucketRefillTask.Wait();
            this.requestGateSemaphore.Dispose();
            this.stopTokenSource.Dispose();
        }

        /// <summary>
        /// Returns how long the first refill waits after the first request: the initial permits' share of the minute, so they are served
        /// without going over the limit. A full bucket waits the whole minute; a single permit waits one interval.
        /// </summary>
        internal static TimeSpan GetFirstRefillDelay(int availableRequests, int requestsPerMinute)
        {
            return TimeSpan.FromTicks(TimeSpan.FromMinutes(1).Ticks * availableRequests / requestsPerMinute);
        }

        /// <summary>
        /// Returns how many whole refill intervals fit in the elapsed time plus the time carried over from the previous pass, and the
        /// leftover to carry into the next one. Taking <see cref="TimeSpan"/> keeps the caller from mixing tick units.
        /// </summary>
        internal static int CalculateReleaseCount(TimeSpan elapsed, TimeSpan interval, TimeSpan carriedOver, out TimeSpan newCarriedOver)
        {
            long totalTicks = carriedOver.Ticks + elapsed.Ticks;
            newCarriedOver = TimeSpan.FromTicks(totalTicks % interval.Ticks);
            long releaseCount = totalTicks / interval.Ticks;
            return releaseCount > int.MaxValue ? int.MaxValue : (int)releaseCount;
        }

        private async Task StartLeakyBucketRefill(TimeSpan interval, int maxCount, TimeSpan firstRefillDelay)
        {
            CancellationToken stopToken = this.stopTokenSource.Token;

            try
            {
                // Start only after the first request goes through.
                while(!this.started)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(10), stopToken).ConfigureAwait(false);
                }

                // Wait out the initial permits' share of the minute before refilling, so they are served without going over the limit.
                await Task.Delay(firstRefillDelay, stopToken).ConfigureAwait(false);

                TimeSpan carriedOver = TimeSpan.Zero;
                Stopwatch stopwatch = new Stopwatch();

                while(true)
                {
                    stopwatch.Restart();
                    await Task.Delay(interval, stopToken).ConfigureAwait(false);
                    stopwatch.Stop();

                    int releaseCount = CalculateReleaseCount(stopwatch.Elapsed, interval, carriedOver, out carriedOver);
                    int releaseCapacity = maxCount - this.requestGateSemaphore.CurrentCount;

                    if(releaseCapacity == 0 || releaseCount == 0)
                    {
                        continue;
                    }

                    releaseCount = releaseCount > releaseCapacity ? releaseCapacity : releaseCount;
                    this.requestGateSemaphore.Release(releaseCount);
                }
            }
            catch(OperationCanceledException) when(stopToken.IsCancellationRequested)
            {
                // Dispose stopped the loop
            }
        }
    }
}
