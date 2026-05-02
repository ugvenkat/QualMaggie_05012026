using Microsoft.EntityFrameworkCore;
using QualMaggie.Api.Data;

namespace QualMaggie.Api.Endpoints;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/health", async (QualMaggieDbContext db, ILogger<Program> log) =>
        {
            try
            {
                // CanConnectAsync is the EF Core idiom - purpose-built for health checks.
                if (await db.Database.CanConnectAsync())
                    return Results.Ok(new { status = "healthy", timestamp = DateTimeOffset.UtcNow });

                return Results.Problem(statusCode: 503, title: "DB unreachable");
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Health check failed: DB unreachable");
                return Results.Problem(statusCode: 503, title: "DB unreachable", detail: ex.Message);
            }
        })
        .WithName("Health")
        .WithSummary("Liveness probe - checks API is running and DB is reachable.")
        .WithDescription("Returns 200 if the API can connect to SQL Server. Used by Docker healthcheck. " +
                         "This is NOT a full operational health rollup - see /api/data/backup-status etc.");
    }
}