namespace Backend.Services;

/// <summary>
/// Reply rate per day over a moving window. Each day's point sums the delivered and replied counts of the
/// WindowDays days ending on that day (a window frame), then divides. Days with no messages still get a point.
/// </summary>
public static class ReplyTrendSql
{
    /// <summary>How many days each point covers, ending on that day.</summary>
    public const int WindowDays = 7;

    /// <summary>Days shown on the chart, ending today.</summary>
    public const int ShownDays = 14;

    public static readonly string Query = $"""
        WITH daily AS (
            SELECT (t.sent_at AT TIME ZONE 'UTC')::date AS day,
                   COUNT(*) FILTER (WHERE t.outcome <> 'bounced') AS delivered,
                   COUNT(*) FILTER (WHERE t.outcome IN ('replied', 'meeting')) AS replied
            FROM public.outreach_touches t
            GROUP BY 1
        ),
        calendar AS (
            SELECT generate_series((now() AT TIME ZONE 'UTC')::date - 30, (now() AT TIME ZONE 'UTC')::date, interval '1 day')::date AS day
        ),
        filled AS (
            SELECT c.day, COALESCE(d.delivered, 0) AS delivered, COALESCE(d.replied, 0) AS replied
            FROM calendar c
            LEFT JOIN daily d ON d.day = c.day
        ),
        windowed AS (
            SELECT day,
                   (SUM(delivered) OVER (ORDER BY day ROWS BETWEEN {WindowDays - 1} PRECEDING AND CURRENT ROW))::bigint AS delivered_window,
                   (SUM(replied) OVER (ORDER BY day ROWS BETWEEN {WindowDays - 1} PRECEDING AND CURRENT ROW))::bigint AS replied_window
            FROM filled
        )
        SELECT day, delivered_window, replied_window
        FROM windowed
        WHERE day > (now() AT TIME ZONE 'UTC')::date - {ShownDays}
        ORDER BY day
        """;
}
