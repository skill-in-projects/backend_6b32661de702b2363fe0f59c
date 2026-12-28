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
    private static readonly string[] Outcomes = { "sent", "replied", "meeting" };
    private static readonly string[] Statuses = { "open", "closed" };

    private readonly OutreachDb _db;

    public OutreachController(OutreachDb db) => _db = db;

    /// <summary>GET /api/outreach/campaigns/funnel - Touches sent, replies and meetings per campaign.</summary>
    [HttpGet("campaigns/funnel")]
    public async Task<IActionResult> Funnel()
    {
        await _db.EnsureReadyAsync();
        var rows = new List<object>();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT c.id, c.name, c.channel,
                   COUNT(t.id) AS sent,
                   COUNT(t.id) FILTER (WHERE t.outcome IN ('replied', 'meeting')) AS replied,
                   COUNT(t.id) FILTER (WHERE t.outcome = 'meeting') AS meetings
            FROM public.outreach_campaigns c
            LEFT JOIN public.outreach_touches t ON t.campaign_id = c.id
            GROUP BY c.id, c.name, c.channel
            ORDER BY c.id
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new
            {
                id = reader.GetInt32(0),
                name = reader.GetString(1),
                channel = reader.GetString(2),
                sent = reader.GetInt64(3),
                replied = reader.GetInt64(4),
                meetings = reader.GetInt64(5),
            });
        }
        return Ok(rows);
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
                    reader.GetString(3), reader.GetString(4), new List<TouchView>());
                leads.Add(lead);
                byId[lead.Id] = lead;
            }
        }

        await using (var cmd = new NpgsqlCommand("""
            SELECT t.lead_id, t.id, c.name, t.channel, t.step, t.sent_at, t.outcome
            FROM public.outreach_touches t
            JOIN public.outreach_campaigns c ON c.id = t.campaign_id
            ORDER BY t.sent_at
            """, conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                byId[reader.GetInt32(0)].Touches.Add(new TouchView(reader.GetInt32(1), reader.GetString(2),
                    reader.GetString(3), reader.GetInt32(4), reader.GetDateTime(5), reader.GetString(6)));
            }
        }
        return Ok(leads);
    }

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
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO public.outreach_touches (lead_id, campaign_id, channel, step, outcome)
            VALUES (@lead, @campaign, @channel,
                    (SELECT COUNT(*) FROM public.outreach_touches WHERE lead_id = @lead)::int + 1, @outcome)
            RETURNING id
            """, conn);
        cmd.Parameters.AddWithValue("lead", body.LeadId);
        cmd.Parameters.AddWithValue("campaign", body.CampaignId);
        cmd.Parameters.AddWithValue("channel", body.Channel);
        cmd.Parameters.AddWithValue("outcome", outcome);
        return Ok(new { id = await cmd.ExecuteScalarAsync() });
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
    /// GET /api/outreach/follow-ups - Open leads with no reply or meeting yet whose last message went out 3 or more days ago.
    /// </summary>
    [HttpGet("follow-ups")]
    public async Task<IActionResult> FollowUps()
    {
        await _db.EnsureReadyAsync();
        var rows = new List<object>();
        await using var conn = await _db.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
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
