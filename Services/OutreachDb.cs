using Npgsql;

namespace Backend.Services;

/// <summary>
/// Database access for Outreach Pulse. The tables are created on the first request (CREATE TABLE IF NOT EXISTS),
/// and a few sample rows are added once while the campaign table is still empty. No timers: the database is only
/// queried when a visitor makes a request.
/// </summary>
public class OutreachDb
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile bool _ready;

    public NpgsqlDataSource DataSource { get; }

    public OutreachDb(IConfiguration configuration)
    {
        DataSource = NpgsqlDataSource.Create(configuration.GetConnectionString("DefaultConnection") ?? "");
    }

    public async Task EnsureReadyAsync()
    {
        if (_ready) return;
        await _lock.WaitAsync();
        try
        {
            if (_ready) return;
            await using var conn = await DataSource.OpenConnectionAsync();
            foreach (var sql in SchemaStatements)
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                await cmd.ExecuteNonQueryAsync();
            }
            await SeedAsync(conn);
            _ready = true;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task SeedAsync(NpgsqlConnection conn)
    {
        await using var check = new NpgsqlCommand("SELECT COUNT(*) FROM public.outreach_campaigns", conn);
        if (Convert.ToInt64(await check.ExecuteScalarAsync()) > 0) return;

        foreach (var sql in SampleStatements)
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static readonly string[] SchemaStatements =
    {
        """
        CREATE TABLE IF NOT EXISTS public.outreach_campaigns (
            id serial PRIMARY KEY,
            name text NOT NULL,
            channel text NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now()
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS public.outreach_leads (
            id serial PRIMARY KEY,
            full_name text NOT NULL,
            company text NOT NULL DEFAULT '',
            email text NOT NULL DEFAULT '',
            status text NOT NULL DEFAULT 'open',
            created_at timestamptz NOT NULL DEFAULT now()
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS public.outreach_touches (
            id serial PRIMARY KEY,
            lead_id integer NOT NULL REFERENCES public.outreach_leads (id) ON DELETE CASCADE,
            campaign_id integer NOT NULL REFERENCES public.outreach_campaigns (id) ON DELETE CASCADE,
            channel text NOT NULL,
            step integer NOT NULL DEFAULT 1,
            sent_at timestamptz NOT NULL DEFAULT now(),
            outcome text NOT NULL DEFAULT 'sent'
        )
        """,
        "CREATE INDEX IF NOT EXISTS outreach_touches_lead_idx ON public.outreach_touches (lead_id)",
        "CREATE INDEX IF NOT EXISTS outreach_touches_campaign_idx ON public.outreach_touches (campaign_id)",
        // Message template per touch. Older touches use their campaign's name as the template.
        "ALTER TABLE public.outreach_touches ADD COLUMN IF NOT EXISTS template text NOT NULL DEFAULT ''",
        """
        UPDATE public.outreach_touches t SET template = c.name
        FROM public.outreach_campaigns c
        WHERE c.id = t.campaign_id AND t.template = ''
        """,
    };

    private static readonly string[] SampleStatements =
    {
        "INSERT INTO public.outreach_campaigns (name, channel) VALUES ('Spring intro email', 'email'), ('CTO LinkedIn outreach', 'linkedin'), ('Partner follow-up', 'email')",
        """
        INSERT INTO public.outreach_leads (full_name, company, email, status) VALUES
            ('Maya Cohen', 'Northwind Labs', 'maya@northwind.example', 'open'),
            ('Daniel Levi', 'Brightpath', 'daniel@brightpath.example', 'open'),
            ('Priya Shah', 'Foldline', 'priya@foldline.example', 'open'),
            ('Tom Becker', 'Keystone Retail', 'tom@keystone.example', 'open'),
            ('Lena Ortiz', 'Harbor Bank', 'lena@harbor.example', 'closed'),
            ('Sam Park', 'Quill Software', 'sam@quill.example', 'open'),
            ('Noa Friedman', 'Brightwave', 'noa@brightwave.example', 'open')
        """,
        """
        INSERT INTO public.outreach_touches (lead_id, campaign_id, channel, step, sent_at, outcome, template)
        SELECT l.id, c.id, v.channel, v.step, now() - v.age, v.outcome, c.name
        FROM (VALUES
            ('Maya Cohen', 'Spring intro email', 'email', 1, interval '12 days', 'replied'),
            ('Maya Cohen', 'CTO LinkedIn outreach', 'linkedin', 2, interval '10 days', 'meeting'),
            ('Daniel Levi', 'Spring intro email', 'email', 1, interval '9 days', 'sent'),
            ('Daniel Levi', 'Spring intro email', 'email', 2, interval '2 days', 'sent'),
            ('Priya Shah', 'CTO LinkedIn outreach', 'linkedin', 1, interval '7 days', 'replied'),
            ('Tom Becker', 'Spring intro email', 'email', 1, interval '6 days', 'sent'),
            ('Sam Park', 'Partner follow-up', 'email', 1, interval '5 days', 'sent'),
            ('Sam Park', 'CTO LinkedIn outreach', 'linkedin', 2, interval '1 day', 'sent'),
            ('Lena Ortiz', 'Spring intro email', 'email', 1, interval '15 days', 'replied'),
            ('Noa Friedman', 'Partner follow-up', 'email', 1, interval '4 days', 'sent')
        ) AS v (lead_name, campaign_name, channel, step, age, outcome)
        JOIN public.outreach_leads l ON l.full_name = v.lead_name
        JOIN public.outreach_campaigns c ON c.name = v.campaign_name
        """,
    };
}
