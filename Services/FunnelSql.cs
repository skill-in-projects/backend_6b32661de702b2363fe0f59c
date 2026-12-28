namespace Backend.Services;

/// <summary>
/// The Funnel query, written as named steps (CTEs). The Funnel screen shows these same steps,
/// so the SQL on screen is the SQL that runs.
/// </summary>
public static class FunnelSql
{
    /// <summary>Each step is one named query. Later steps read the names of the steps before them.</summary>
    public static readonly (string Name, string Sql)[] Steps =
    {
        ("lead_progress", """
            SELECT campaign_id, lead_id,
                   BOOL_OR(outcome <> 'bounced') AS got_delivered,
                   BOOL_OR(outcome = 'bounced') AS got_bounced,
                   BOOL_OR(outcome IN ('replied', 'meeting')) AS got_reply,
                   BOOL_OR(outcome = 'meeting') AS got_meeting
            FROM public.outreach_touches
            GROUP BY campaign_id, lead_id
            """),
        ("sequenced", "SELECT campaign_id, COUNT(*) AS leads FROM lead_progress GROUP BY campaign_id"),
        ("delivered", "SELECT campaign_id, COUNT(*) AS leads FROM lead_progress WHERE got_delivered GROUP BY campaign_id"),
        ("bounced", "SELECT campaign_id, COUNT(*) AS leads FROM lead_progress WHERE got_bounced GROUP BY campaign_id"),
        ("replied", "SELECT campaign_id, COUNT(*) AS leads FROM lead_progress WHERE got_reply GROUP BY campaign_id"),
        ("meeting", "SELECT campaign_id, COUNT(*) AS leads FROM lead_progress WHERE got_meeting GROUP BY campaign_id"),
    };

    /// <summary>The last step: one row per campaign with the counts.</summary>
    public const string Result = """
        SELECT c.id, c.name, c.channel,
               COALESCE(sequenced.leads, 0) AS sequenced,
               COALESCE(delivered.leads, 0) AS delivered,
               COALESCE(replied.leads, 0) AS replied,
               COALESCE(meeting.leads, 0) AS meeting,
               COALESCE(bounced.leads, 0) AS bounced
        FROM public.outreach_campaigns c
        LEFT JOIN sequenced ON sequenced.campaign_id = c.id
        LEFT JOIN delivered ON delivered.campaign_id = c.id
        LEFT JOIN replied ON replied.campaign_id = c.id
        LEFT JOIN meeting ON meeting.campaign_id = c.id
        LEFT JOIN bounced ON bounced.campaign_id = c.id
        ORDER BY c.id
        """;

    /// <summary>The whole query that runs: all the steps, then the result.</summary>
    public static readonly string Full =
        "WITH " + string.Join(",\n", Steps.Select(s => $"{s.Name} AS (\n{s.Sql}\n)")) + "\n" + Result;
}
