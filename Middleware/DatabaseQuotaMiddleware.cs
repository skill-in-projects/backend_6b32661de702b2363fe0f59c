using System.Text.Json;

namespace Backend.Middleware;

/// <summary>
/// When the project's monthly database time is used up, the database refuses queries. This answers 503
/// { code: "database_resting" } so visitors see a calm message instead of an error. Other database errors are not changed.
/// </summary>
public class DatabaseQuotaMiddleware
{
    private readonly RequestDelegate _next;

    public DatabaseQuotaMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex) when (IsQuotaRefusal(ex) && !context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                code = "database_resting",
                error = "This app is resting and will be back soon.",
            }));
        }
    }

    private static bool IsQuotaRefusal(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex.Message.Contains("exceeded", StringComparison.OrdinalIgnoreCase) &&
                ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
