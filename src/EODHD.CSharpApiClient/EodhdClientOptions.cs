using System;

namespace EODHD.CSharpApiClient
{
    /// <summary>
    /// Configuration options passed to <see cref="EodhdClient"/> at construction time.
    /// </summary>
    public sealed class EodhdClientOptions
    {
        /// <summary>
        /// Gets or sets the API base URL. Defaults to <c>https://eodhd.com/api/</c>.
        /// </summary>
        public Uri BaseUri { get; set; } = new Uri("https://eodhd.com/api/");

        /// <summary>
        /// Gets or sets the EODHD API token, sent as the <c>api_token</c> query parameter. Required.
        /// </summary>
        public string ApiToken { get; set; }

        /// <summary>
        /// Gets or sets the value sent in the <c>User-Agent</c> header.
        /// Defaults to <c>EODHD.CSharpApiClient/1.0</c>.
        /// </summary>
        public string UserAgent { get; set; } = "EODHD.CSharpApiClient/1.0";

        /// <summary>
        /// Gets or sets the per-request HTTP timeout. Default: 5 minutes (suitable for large bulk fetches).
        /// </summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Gets or sets an optional client-side rate limit in requests per minute. When set to a positive
        /// value the client gates every request through a leaky-bucket limiter that spreads the requests
        /// evenly over the minute, as EODHD asks, with a bucket of a few permits rather than the whole
        /// minute's allowance. <c>null</c> (the default) disables client-side limiting and relies on the server.
        /// </summary>
        public int? MaxRequestsPerMinute { get; set; }

        /// <summary>
        /// Gets or sets how many times a request the API answers with HTTP 429 Too Many Requests is sent again, after waiting
        /// the <c>Retry-After</c> it sends. When it sends none, the wait starts at 5 seconds and doubles on each retry, capped at
        /// <see cref="MaxRateLimitWait"/>. 0 throws the first 429. Default: 3.
        /// </summary>
        public int MaxRateLimitRetries { get; set; } = 3;

        /// <summary>
        /// Gets or sets the longest wait before asking again after a 429. A 429 whose <c>Retry-After</c> asks for a longer wait is
        /// thrown at once, with <see cref="Exceptions.EodhdHttpException.RetryAfter"/> set; without a <c>Retry-After</c>, the
        /// backoff is capped at this wait, and a zero wait throws the 429 at once. Default: 1 minute.
        /// </summary>
        public TimeSpan MaxRateLimitWait { get; set; } = TimeSpan.FromMinutes(1);
    }
}
