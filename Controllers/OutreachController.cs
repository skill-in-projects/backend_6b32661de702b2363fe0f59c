using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

/// <summary>Outreach Pulse: campaigns, leads, the touches sent to them, and the follow-up list.</summary>
[ApiController]
[Route("api/outreach")]
public class OutreachController : ControllerBase
{
    private static readonly string[] Channels = { "email", "linkedin" };
    private static readonly string[] Outcomes = { "sent", "replied", "meeting", "bounced" };
    private static readonly string[] Statuses = { "open", "closed" };

    /// <summary>Days without a reply after the last message before a lead counts as gone cold.</summary>
    public const int ColdAfterDays = 21;

    private readonly OutreachDb _db;

    public OutreachController(OutreachDb db) => _db = db;

    /// <summary>GET /api/outreach/campaigns/funnel - Leads per campaign at each stage: sequenced, delivered, replied, meeting.</summary>
    [HttpGet("campaigns/funnel")]
    public async Task<IActionResult> Funnel()
    {
        await _db.EnsureReadyAsync();
        var rows = new List<object>();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(FunnelSql.Full, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new
            {
                id = reader.GetInt32(0),
                name = reader.GetString(1),
                channel = reader.GetString(2),
                sequenced = reader.GetInt64(3),
                delivered = reader.GetInt64(4),
                replied = reader.GetInt64(5),
                meeting = reader.GetInt64(6),
                bounced = reader.GetInt64(7),
            });
        }
        return Ok(rows);
    }

    /// <summary>GET /api/outreach/campaigns/funnel/steps - The funnel query as named steps, for the Show query panel.</summary>
    [HttpGet("campaigns/funnel/steps")]
    public IActionResult FunnelSteps() =>
        Ok(FunnelSql.Steps.Select(s => new { name = s.Name, sql = s.Sql })
            .Append(new { name = "result", sql = FunnelSql.Result }));

    /// <summary>
    /// GET /api/outreach/campaigns/funnel/trend - Reply rate for each of the last 14 days, over a moving window of days
    /// ending on that day. A null rate means no messages went out in that window.
    /// </summary>
    [HttpGet("campaigns/funnel/trend")]
    public async Task<IActionResult> ReplyTrend()
    {
        await _db.EnsureReadyAsync();
        var points = new List<object>();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(ReplyTrendSql.Query, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var delivered = reader.GetInt64(1);
            var replied = reader.GetInt64(2);
            points.Add(new
            {
                day = reader.GetDateTime(0).ToString("yyyy-MM-dd"),
                delivered,
                replied,
                rate = delivered == 0 ? (double?)null : Math.Round(replied * 100.0 / delivered, 1),
            });
        }
        return Ok(new { windowDays = ReplyTrendSql.WindowDays, points });
    }

    /// <summary>POST /api/outreach/campaigns - Start a new campaign.</summary>
    [HttpPost("campaigns")]
    public async Task<IActionResult> CreateCampaign([FromBody] NewCampaign body)
    {
        if (string.IsNullOrWhiteSpace(body.Name)) return BadRequest(new { error = "Give the campaign a name." });
        if (!Channels.Contains(body.Channel)) return BadRequest(new { error = "Choose email or LinkedIn." });

        await _db.EnsureReadyAsync();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO public.outreach_campaigns (name, channel) VALUES (@name, @channel) RETURNING id", conn);
        cmd.Parameters.AddWithValue("name", body.Name.Trim());
        cmd.Parameters.AddWithValue("channel", body.Channel);
        return Ok(new { id = await cmd.ExecuteScalarAsync() });
    }

    /// <summary>GET /api/outreach/leads - Every lead with its touches, oldest touch first.</summary>
    [HttpGet("leads")]
    public async Task<IActionResult> Leads()
    {
        await _db.EnsureReadyAsync();
        var leads = new List<LeadView>();
        var byId = new Dictionary<int, LeadView>();
        await using var conn = await _db.DataSource.OpenConnectionAsync();

        await using (var cmd = new NpgsqlCommand(
            "SELECT id, full_name, company, email, status FROM public.outreach_leads ORDER BY id", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var lead = new LeadView(reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), false, new List<TouchView>());
                leads.Add(lead);
                byId[lead.Id] = lead;
            }
        }

        // LAG gives the days since the lead's previous touch (null for the first one).
        await using (var cmd = new NpgsqlCommand("""
            SELECT t.lead_id, t.id, c.name, t.channel, t.step, t.sent_at, t.outcome,
                   FLOOR(EXTRACT(EPOCH FROM t.sent_at - LAG(t.sent_at) OVER (PARTITION BY t.lead_id ORDER BY t.sent_at)) / 86400)::int
                       AS days_since_previous
            FROM public.outreach_touches t
            JOIN public.outreach_campaigns c ON c.id = t.campaign_id
            ORDER BY t.sent_at
            """, conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                byId[reader.GetInt32(0)].Touches.Add(new TouchView(reader.GetInt32(1), reader.GetString(2),
                    reader.GetString(3), reader.GetInt32(4), reader.GetDateTime(5), reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetInt32(7)));
            }
        }
        leads = leads.Select(l => l with { GoneCold = IsGoneCold(l) }).ToList();
        return Ok(leads);
    }

    /// <summary>Open, no reply or meeting yet, and the last message went out ColdAfterDays or more ago.</summary>
    private static bool IsGoneCold(LeadView lead) =>
        lead.Status == "open"
        && lead.Touches.Count > 0
        && !lead.Touches.Any(t => t.Outcome is "replied" or "meeting")
        && DateTime.UtcNow - lead.Touches.Max(t => t.SentAt) >= TimeSpan.FromDays(ColdAfterDays);

    /// <summary>POST /api/outreach/leads - Add a lead.</summary>
    [HttpPost("leads")]
    public async Task<IActionResult> AddLead([FromBody] NewLead body)
    {
        if (string.IsNullOrWhiteSpace(body.FullName)) return BadRequest(new { error = "Give the lead a name." });

        await _db.EnsureReadyAsync();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO public.outreach_leads (full_name, company, email) VALUES (@name, @company, @email) RETURNING id", conn);
        cmd.Parameters.AddWithValue("name", body.FullName.Trim());
        cmd.Parameters.AddWithValue("company", (body.Company ?? "").Trim());
        cmd.Parameters.AddWithValue("email", (body.Email ?? "").Trim());
        return Ok(new { id = await cmd.ExecuteScalarAsync() });
    }

    /// <summary>PUT /api/outreach/leads/{id}/status - Keep a lead open or close it (closed leads leave the follow-up list).</summary>
    [HttpPut("leads/{id:int}/status")]
    public async Task<IActionResult> SetLeadStatus(int id, [FromBody] LeadStatus body)
    {
        if (!Statuses.Contains(body.Status)) return BadRequest(new { error = "Unknown status." });

        await _db.EnsureReadyAsync();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("UPDATE public.outreach_leads SET status = @status WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("status", body.Status);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync() == 0 ? NotFound(new { error = "Lead not found." }) : NoContent();
    }

    /// <summary>POST /api/outreach/touches - Log a message sent to a lead as part of a campaign.</summary>
    [HttpPost("touches")]
    public async Task<IActionResult> LogTouch([FromBody] NewTouch body)
    {
        var outcome = body.Outcome ?? "sent";
        if (!Channels.Contains(body.Channel)) return BadRequest(new { error = "Choose email or LinkedIn." });
        if (!Outcomes.Contains(outcome)) return BadRequest(new { error = "Unknown outcome." });

        await _db.EnsureReadyAsync();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        // A blank template uses the campaign's name.
        // DaysAgo is only for the practice data: it sets when the message went out (default: now).
        var daysAgo = body.DaysAgo ?? 0;
        if (daysAgo < 0) return BadRequest(new { error = "The date cannot be in the future." });

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO public.outreach_touches (lead_id, campaign_id, channel, step, sent_at, outcome, template)
            VALUES (@lead, @campaign, @channel,
                    (SELECT COUNT(*) FROM public.outreach_touches WHERE lead_id = @lead)::int + 1,
                    now() - make_interval(days => @daysAgo), @outcome,
                    COALESCE(NULLIF(@template, ''), (SELECT name FROM public.outreach_campaigns WHERE id = @campaign)))
            RETURNING id
            """, conn);
        cmd.Parameters.AddWithValue("lead", body.LeadId);
        cmd.Parameters.AddWithValue("campaign", body.CampaignId);
        cmd.Parameters.AddWithValue("channel", body.Channel);
        cmd.Parameters.AddWithValue("outcome", outcome);
        cmd.Parameters.AddWithValue("template", (body.Template ?? "").Trim());
        cmd.Parameters.AddWithValue("daysAgo", daysAgo);
        return Ok(new { id = await cmd.ExecuteScalarAsync() });
    }

    /// <summary>
    /// GET /api/outreach/replies/by-template - Replies credited to each message template. Each lead's first reply
    /// is credited to one touch: the last touch sent before the reply, or the reply touch itself if there was none.
    /// </summary>
    [HttpGet("replies/by-template")]
    public async Task<IActionResult> RepliesByTemplate()
    {
        await _db.EnsureReadyAsync();
        var rows = new List<object>();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(ReplyCreditSql.Query, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new { template = reader.GetString(0), replies = reader.GetInt64(1) });
        }
        return Ok(rows);
    }

    /// <summary>PUT /api/outreach/touches/{id} - Record what came back: sent, replied or meeting.</summary>
    [HttpPut("touches/{id:int}")]
    public async Task<IActionResult> SetOutcome(int id, [FromBody] TouchOutcome body)
    {
        if (!Outcomes.Contains(body.Outcome)) return BadRequest(new { error = "Unknown outcome." });

        await _db.EnsureReadyAsync();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("UPDATE public.outreach_touches SET outcome = @outcome WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("outcome", body.Outcome);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync() == 0 ? NotFound(new { error = "Touch not found." }) : NoContent();
    }

    /// <summary>
    /// GET /api/outreach/follow-ups - Open leads with no reply or meeting yet whose last message went out 3 or more days ago,
    /// and not yet gone cold.
    /// </summary>
    [HttpGet("follow-ups")]
    public async Task<IActionResult> FollowUps()
    {
        await _db.EnsureReadyAsync();
        var rows = new List<object>();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($"""
            SELECT l.id, l.full_name, l.company,
                   COUNT(t.id) AS touches,
                   MAX(t.sent_at) AS last_sent_at,
                   (SELECT t2.campaign_id FROM public.outreach_touches t2
                     WHERE t2.lead_id = l.id ORDER BY t2.sent_at DESC LIMIT 1) AS last_campaign_id,
                   (SELECT t2.channel FROM public.outreach_touches t2
                     WHERE t2.lead_id = l.id ORDER BY t2.sent_at DESC LIMIT 1) AS last_channel
            FROM public.outreach_leads l
            JOIN public.outreach_touches t ON t.lead_id = l.id
            WHERE l.status = 'open'
            GROUP BY l.id, l.full_name, l.company
            HAVING NOT BOOL_OR(t.outcome IN ('replied', 'meeting'))
               AND MAX(t.sent_at) < now() - interval '3 days'
               AND MAX(t.sent_at) >= now() - make_interval(days => {ColdAfterDays})
            ORDER BY MAX(t.sent_at)
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new
            {
                id = reader.GetInt32(0),
                fullName = reader.GetString(1),
                company = reader.GetString(2),
                touches = reader.GetInt64(3),
                lastSentAt = reader.GetDateTime(4),
                lastCampaignId = reader.GetInt32(5),
                lastChannel = reader.GetString(6),
            });
        }
        return Ok(rows);
    }
}
