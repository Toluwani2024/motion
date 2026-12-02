using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Motion.Api.Data;
using Motion.Api.Services;

namespace Motion.Api.Controllers;

public record CreateNightRequest(string Title, string? Vibe, string? Spot, string? MeetTime,
                                 string? Note, string Alias, string? Icon);
public record JoinNightRequest(string Alias, string? Icon);
public record SetStatusRequest(string Status);

[ApiController]
[Route("api/nights")]
public class NightsController(MotionDbContext db, GuestTokenService tokens) : ControllerBase
{
    private const string CodeChars = "abcdefghjkmnpqrstuvwxyz23456789";

    // POST /api/nights : start a night, become its host
    [HttpPost]
    public async Task<IActionResult> Create(CreateNightRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Alias))
            return BadRequest(new { error = "Title and alias are required." });

        // Same phone, same identity: reuse the guest id if a valid token was sent
        var guestId = CurrentGuestId() ?? Guid.NewGuid();

        var night = new Night
        {
            Code = await NewCode(),
            Title = Clip(req.Title, 40)!,
            Vibe = Clip(req.Vibe, 30),
            CurrentSpot = Clip(req.Spot, 60),
            MeetTime = Clip(req.MeetTime, 10),
            Note = Clip(req.Note, 120),
            HostGuestId = guestId
        };
        var member = new Member
        {
            NightId = night.Id,
            GuestId = guestId,
            Alias = Clip(req.Alias, 20)!,
            Icon = Clip(req.Icon, 8) ?? "⚡",
            Role = MemberRole.Host
        };

        db.Nights.Add(night);
        db.Members.Add(member);
        db.Events.Add(new NightEvent { NightId = night.Id, MemberId = member.Id, Kind = "night_created" });
        await db.SaveChangesAsync();

        return Ok(new { nightId = night.Id, code = night.Code, memberId = member.Id,
                        token = tokens.Create(guestId) });
    }

    // POST /api/nights/{code}/join : a friend joins with an alias.
    // If the phone sends its saved token, it keeps its seat instead of making a second one.
    [HttpPost("{code}/join")]
    public async Task<IActionResult> Join(string code, JoinNightRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Alias))
            return BadRequest(new { error = "Alias is required." });

        var c = code.Trim().ToLowerInvariant();
        var night = await db.Nights.FirstOrDefaultAsync(n =>
            n.Code == c && n.Status == NightStatus.Live && n.ExpiresAt > DateTime.UtcNow);
        if (night is null)
            return NotFound(new { error = "Night not found or already ended." });

        var alias = Clip(req.Alias, 20)!;
        var icon = Clip(req.Icon, 8) ?? "⚡";
        var known = CurrentGuestId();
        var guestId = known ?? Guid.NewGuid();

        // Returning guest: update the existing seat, do not add another
        if (known is not null)
        {
            var existing = await db.Members.FirstOrDefaultAsync(m =>
                m.NightId == night.Id && m.GuestId == known);
            if (existing is not null)
            {
                existing.Alias = alias;
                existing.Icon = icon;
                await db.SaveChangesAsync();
                return Ok(new { nightId = night.Id, memberId = existing.Id,
                                token = tokens.Create(guestId), rejoined = true });
            }
        }

        var member = new Member { NightId = night.Id, GuestId = guestId, Alias = alias, Icon = icon };
        db.Members.Add(member);
        db.Events.Add(new NightEvent { NightId = night.Id, MemberId = member.Id, Kind = "member_joined" });
        night.LastActivityAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        return Ok(new { nightId = night.Id, memberId = member.Id,
                        token = tokens.Create(guestId), rejoined = false });
    }

    // GET /api/nights/{code} : members only
    [Authorize]
    [HttpGet("{code}")]
    public async Task<IActionResult> Get(string code)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });

        var members = await db.Members.Where(m => m.NightId == night.Id).ToListAsync();
        return Ok(new
        {
            night.Id, night.Code, night.Title, night.Vibe,
            spot = night.CurrentSpot, night.MeetTime, night.Note,
            status = night.Status.ToString(), night.ExpiresAt,
            me = new { me.Id, role = me.Role.ToString() },
            members = members.Select(m => new
            {
                m.Id, m.Alias, m.Icon,
                role = m.Role.ToString(), status = m.Status.ToString()
            })
        });
    }

    // PUT /api/nights/{code}/status : change MY status
    [Authorize]
    [HttpPut("{code}/status")]
    public async Task<IActionResult> SetStatus(string code, SetStatusRequest req)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });
        if (night.Status != NightStatus.Live)
            return BadRequest(new { error = "This night has ended." });

        // accepts: coming, maybe, staying_put, home_safe (any capitalization)
        var raw = (req.Status ?? "").Replace("_", "");
        if (!Enum.TryParse<MemberStatus>(raw, true, out var status) || !Enum.IsDefined(status))
            return BadRequest(new { error = "Status must be coming, maybe, staying_put or home_safe." });

        me.Status = status;
        me.HomeAt = status == MemberStatus.HomeSafe ? DateTime.UtcNow : null;
        night.LastActivityAt = DateTime.UtcNow;
        db.Events.Add(new NightEvent
        {
            NightId = night.Id,
            MemberId = me.Id,
            Kind = "status_changed",
            PayloadJson = JsonSerializer.Serialize(new { status = status.ToString() })
        });
        await db.SaveChangesAsync();

        return Ok(new { memberId = me.Id, status = status.ToString() });
    }

    // GET /api/nights/{code}/events?afterId=0 : the activity feed
    [Authorize]
    [HttpGet("{code}/events")]
    public async Task<IActionResult> Events(string code, long afterId = 0)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });

        var latest = await db.Events
            .Where(e => e.NightId == night.Id && e.Id > afterId)
            .OrderByDescending(e => e.Id)
            .Take(50)
            .ToListAsync();

        var people = await db.Members
            .Where(m => m.NightId == night.Id)
            .ToDictionaryAsync(m => m.Id);

        return Ok(latest.OrderBy(e => e.Id).Select(e => new
        {
            e.Id,
            e.Kind,
            e.CreatedAt,
            payload = e.PayloadJson,
            who = e.MemberId is Guid mid && people.TryGetValue(mid, out var p)
                ? new { p.Id, p.Alias, p.Icon }
                : null
        }));
    }

    // ---- helpers ----

    // Reads the guest id out of the token, if there is a valid one
    private Guid? CurrentGuestId()
    {
        var sub = User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(sub, out var id) ? id : null;
    }

    // Finds the night by code AND checks the caller is a member of it
    private async Task<(Night? night, Member? me)> Resolve(string code)
    {
        var guestId = CurrentGuestId();
        if (guestId is null) return (null, null);

        var c = code.Trim().ToLowerInvariant();
        var night = await db.Nights.FirstOrDefaultAsync(n => n.Code == c);
        if (night is null) return (null, null);

        var me = await db.Members.FirstOrDefaultAsync(m =>
            m.NightId == night.Id && m.GuestId == guestId);
        return me is null ? (null, null) : (night, me);
    }

    private async Task<string> NewCode()
    {
        while (true)
        {
            var code = new string(Enumerable.Range(0, 6)
                .Select(_ => CodeChars[Random.Shared.Next(CodeChars.Length)]).ToArray());
            if (!await db.Nights.AnyAsync(n => n.Code == code)) return code;
        }
    }

    private static string? Clip(string? s, int max)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        return s.Length <= max ? s : s[..max];
    }
}