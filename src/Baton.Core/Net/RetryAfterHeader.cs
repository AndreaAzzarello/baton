using System.Globalization;
using System.Net;

namespace Baton.Core.Net;

/// <summary>Reads the Retry-After header of a 429 or 503 response; shared by the download engine and the grabber.</summary>
public static class RetryAfterHeader
{
    /// <summary>Anything a server asks beyond this is "a day": the value is never trusted further.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromDays(1);

    /// <summary>
    /// How long the response asks to wait (seconds or an HTTP date); null when it does not say. Never negative, never
    /// above <see cref="Limit"/>, never throws: a date in the past is "no wait"; a negative number or garbage is "not said".
    /// </summary>
    public static TimeSpan? Parse(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
            return Clamp(delta);
        if (header?.Date is { } date)
            return date > now ? Clamp(date - now) : TimeSpan.Zero;
        // Some servers send a value the typed header cannot parse (e.g. "1.5").
        // "1e300" or "Infinity" would overflow a TimeSpan: anything beyond a day is simply "a day".
        if (response.Headers.TryGetValues("Retry-After", out var raw)
            && double.TryParse(raw.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
            return double.IsFinite(seconds) && seconds < Limit.TotalSeconds ? TimeSpan.FromSeconds(seconds) : Limit;
        return null;
    }

    private static TimeSpan Clamp(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value > Limit ? Limit : value;

    public static bool IsBusy(HttpStatusCode status) => status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
}

/// <summary>An HTTP 429 or 503; carries what the server asked as Retry-After.</summary>
public sealed class HttpBusyException(string message, HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException(message, null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>The server asks to come back later than the engine waits in place: the download goes back to the queue until then.</summary>
public sealed class RetryLaterException(TimeSpan wait, Exception? inner = null)
    : Exception($"The server asks to retry in {wait}.", inner)
{
    public TimeSpan Wait { get; } = wait;
}
