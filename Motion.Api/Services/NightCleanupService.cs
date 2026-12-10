using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Motion.Api.Data;
using Motion.Api.Hubs;

namespace Motion.Api.Services;

// Runs in the background for as long as the API is running
public class NightCleanupService(IServiceScopeFactory scopes, ILogger<NightCleanupService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await CleanOnce(stoppingToken); }
            catch (Exception ex) { log.LogError(ex, "Night cleanup failed"); }

            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
            catch (TaskCanceledException) { break; }
        }
    }

    private async Task CleanOnce(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MotionDbContext>();
        var hub = scope.ServiceProvider.GetRequiredService<IHubContext<NightHub>>();
        var now = DateTime.UtcNow;

        // 1. Nights past their expiry time become Ended
        var expired = await db.Nights
            .Where(n => n.Status == NightStatus.Live && n.ExpiresAt <= now)
            .ToListAsync(ct);
        foreach (var n in expired)
        {
            n.Status = NightStatus.Ended;
            n.LastActivityAt = now;
            db.Events.Add(new NightEvent
            {
                NightId = n.Id,
                Kind = "night_ended",
                PayloadJson = "{\"reason\":\"expired\"}"
            });
        }
        if (expired.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            foreach (var n in expired)
            {
                try
                {
                    await hub.Clients.Group(NightHub.Group(n.Id))
                        .SendAsync("nightChanged", new { kind = "night_ended" }, ct);
                }
                catch { /* phones will catch up on their next refresh */ }
            }
        }

        // 2. Nights that ended more than 7 days ago are deleted, with everything inside them
        var cutoff = now.AddDays(-7);
        var deleted = await db.Nights
            .Where(n => n.Status == NightStatus.Ended && n.LastActivityAt < cutoff)
            .ExecuteDeleteAsync(ct);
        if (deleted > 0) log.LogInformation("Deleted {Count} old nights", deleted);

        // 3. Locations do not linger: stale ones go, and so does every one on an ended night
        await db.Locations
            .Where(l => l.UpdatedAt < now.AddMinutes(-30))
            .ExecuteDeleteAsync(ct);
        await db.Locations
            .Where(l => db.Nights.Any(n => n.Id == l.NightId && n.Status == NightStatus.Ended))
            .ExecuteDeleteAsync(ct);
    }
}