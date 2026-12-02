using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Motion.Api.Data;

namespace Motion.Api.Hubs;

[Authorize]
public class NightHub(MotionDbContext db) : Hub
{
    public static string Group(Guid nightId) => $"night-{nightId}";

    // The phone calls this after connecting: "put me in the room for this night"
    public async Task JoinNight(string code)
    {
        var sub = Context.User?.FindFirstValue("sub")
                  ?? Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(sub, out var guestId))
            throw new HubException("Not signed in.");

        var c = code.Trim().ToLowerInvariant();
        var night = await db.Nights.FirstOrDefaultAsync(n => n.Code == c);
        var isMember = night is not null &&
            await db.Members.AnyAsync(m => m.NightId == night.Id && m.GuestId == guestId);
        if (night is null || !isMember)
            throw new HubException("Night not found.");

        await Groups.AddToGroupAsync(Context.ConnectionId, Group(night.Id));
    }
}