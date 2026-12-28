namespace Backend.Services;

/// <summary>
/// Which message template earned each reply. Every lead's first reply is credited to exactly one of its touches,
/// picked with ROW_NUMBER: the last touch sent before the reply (ranked latest first), or the reply touch itself
/// when nothing came before it.
/// </summary>
public static class ReplyCreditSql
{
    public const string Query = """
        WITH reply_touches AS (
            -- The first touch that got a reply or a meeting, one per lead
            SELECT lead_id, reply_touch_id, reply_at
            FROM (
                SELECT t.id AS reply_touch_id, t.lead_id, t.sent_at AS reply_at,
                       ROW_NUMBER() OVER (PARTITION BY t.lead_id ORDER BY t.sent_at) AS rn
                FROM public.outreach_touches t
                WHERE t.outcome IN ('replied', 'meeting')
            ) ranked
            WHERE rn = 1
        ),
        earlier_touches AS (
            -- Touches sent to the same lead before the reply, latest first
            SELECT r.lead_id, t.template,
                   ROW_NUMBER() OVER (PARTITION BY r.lead_id ORDER BY t.sent_at DESC) AS rn
            FROM reply_touches r
            JOIN public.outreach_touches t ON t.lead_id = r.lead_id AND t.sent_at < r.reply_at
        ),
        credited AS (
            -- Exactly one touch per reply
            SELECT lead_id, template FROM earlier_touches WHERE rn = 1
            UNION ALL
            SELECT r.lead_id, t.template
            FROM reply_touches r
            JOIN public.outreach_touches t ON t.id = r.reply_touch_id
            WHERE NOT EXISTS (SELECT 1 FROM earlier_touches e WHERE e.lead_id = r.lead_id)
        ),
        templates AS (
            SELECT DISTINCT template FROM public.outreach_touches
        )
        SELECT tp.template, COUNT(cr.lead_id) AS replies
        FROM templates tp
        LEFT JOIN credited cr ON cr.template = tp.template
        GROUP BY tp.template
        ORDER BY replies DESC, tp.template
        """;
}
