namespace Backend.Models;

// Requests from the Outreach Pulse screens.
public record NewCampaign(string Name, string Channel);

public record NewLead(string FullName, string? Company, string? Email);

public record NewTouch(int LeadId, int CampaignId, string Channel, string? Outcome, string? Template, int? DaysAgo);

public record TouchOutcome(string Outcome);

public record LeadStatus(string Status);

// Answers sent back to the Outreach Pulse screens.
public record TouchView(int Id, string Campaign, string Channel, int Step, DateTime SentAt, string Outcome, int? DaysSincePrevious);

public record LeadView(int Id, string FullName, string Company, string Email, string Status, bool GoneCold, List<TouchView> Touches);
