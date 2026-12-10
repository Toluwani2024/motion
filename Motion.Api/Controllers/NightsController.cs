using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Motion.Api.Data;
using Motion.Api.Services;
using Microsoft.AspNetCore.SignalR;
using Motion.Api.Hubs;
using Microsoft.AspNetCore.RateLimiting;

namespace Motion.Api.Controllers;

public record CreateNightRequest(string Title, string? Vibe, string? Spot, string? MeetTime,
                                 string? Note, string Alias, string? Icon);
public record JoinNightRequest(string Alias, string? Icon);
public record SetStatusRequest(string Status);
public record ProposeSpotRequest(string Name, string? Area, string? Note);
public record CastVoteRequest(Guid ProposalId);
public record LocationRequest(double Lat, double Lng, double? AccuracyM);

[ApiController]
[Route("api/nights")]
public class NightsController(MotionDbContext db, GuestTokenService tokens, IHubContext<NightHub> hub) : ControllerBase
{
    private const string CodeChars = "abcdefghjkmnpqrstuvwxyz23456789";
    private const int LocationLifetimeMinutes = 15;

    // ================= STEP 3: create, join, read =================

    // POST /api/nights : start a night, become its host
    [EnableRateLimiting("create-night")]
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
    [EnableRateLimiting("join-night")]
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
                await Notify(night.Id, "member_updated");
                return Ok(new { nightId = night.Id, memberId = existing.Id,
                                token = tokens.Create(guestId), rejoined = true });
            }
        }

        // A night is for a group of friends, not a crowd (people already in can still come back)
        if (await db.Members.CountAsync(m => m.NightId == night.Id) >= 50)
            return Conflict(new { error = "This night is full (50 people)." });

        var member = new Member { NightId = night.Id, GuestId = guestId, Alias = alias, Icon = icon };
        db.Members.Add(member);
        db.Events.Add(new NightEvent { NightId = night.Id, MemberId = member.Id, Kind = "member_joined" });
        night.LastActivityAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await Notify(night.Id, "member_joined");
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

    // ================= STEP 4: status and feed =================

    // PUT /api/nights/{code}/status : change MY status
    [Authorize]
    [HttpPut("{code}/status")]
    public async Task<IActionResult> SetStatus(string code, SetStatusRequest req)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });

        // accepts: coming, maybe, staying_put, home_safe (any capitalization)
        var raw = (req.Status ?? "").Replace("_", "");
        if (!Enum.TryParse<MemberStatus>(raw, true, out var status) || !Enum.IsDefined(status))
            return BadRequest(new { error = "Status must be coming, maybe, staying_put or home_safe." });

        // After the host ends the night, people can still tell the group they got home
        if (night.Status != NightStatus.Live && status != MemberStatus.HomeSafe)
            return BadRequest(new { error = "This night has ended. You can still mark yourself home safe." });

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

        // Home safe means the night is over for this person: stop sharing their location
        if (status == MemberStatus.HomeSafe)
            await db.Locations.Where(l => l.MemberId == me.Id).ExecuteDeleteAsync();

        await Notify(night.Id, "status_changed");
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

    // ================= STEP 5: proposals, voting, closing =================

    // POST /api/nights/{code}/proposals : suggest the next spot
    [Authorize]
    [HttpPost("{code}/proposals")]
    public async Task<IActionResult> Propose(string code, ProposeSpotRequest req)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });
        if (night.Status != NightStatus.Live)
            return BadRequest(new { error = "This night has ended." });
        if (string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { error = "Give the spot a name." });

        var name = Clip(req.Name, 60)!;

        // One open vote per night. The first proposal starts it.
        var poll = await db.Polls.FirstOrDefaultAsync(p =>
            p.NightId == night.Id && p.Status == PollStatus.Open);

        // The old vote ran out of time: close it, so this proposal starts a new one
        if (poll is not null && poll.ClosesAt <= DateTime.UtcNow)
        {
            await ClosePoll(night, poll);
            poll = null;
        }

        if (poll is null)
        {
            poll = new Poll { NightId = night.Id, ClosesAt = DateTime.UtcNow.AddMinutes(10) };
            db.Polls.Add(poll);
        }
        else
        {
            var spots = await db.Proposals.Where(p => p.PollId == poll.Id)
                .Select(p => p.Name).ToListAsync();
            if (spots.Count >= 6)
                return BadRequest(new { error = "That vote already has 6 spots." });
            if (spots.Any(s => s.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return Conflict(new { error = "That spot is already in the vote." });
        }

        var proposal = new Proposal
        {
            PollId = poll.Id,
            NightId = night.Id,
            Name = name,
            Area = Clip(req.Area, 60),
            Note = Clip(req.Note, 120),
            ProposedByMemberId = me.Id
        };
        db.Proposals.Add(proposal);
        db.Events.Add(new NightEvent
        {
            NightId = night.Id,
            MemberId = me.Id,
            Kind = "spot_proposed",
            PayloadJson = JsonSerializer.Serialize(new { spot = name })
        });
        night.LastActivityAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await Notify(night.Id, "spot_proposed");
        return Ok(new { pollId = poll.Id, proposalId = proposal.Id, spot = name, closesAt = poll.ClosesAt });
    }

    // GET /api/nights/{code}/poll : the current vote and its spots
    [Authorize]
    [HttpGet("{code}/poll")]
    public async Task<IActionResult> CurrentPoll(string code)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });

        var poll = await db.Polls.Where(p => p.NightId == night.Id)
            .OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync();
        if (poll is null) return Ok(new { poll = (object?)null });

        // Time is up: close it now and pick the winner
        if (poll.Status == PollStatus.Open && poll.ClosesAt <= DateTime.UtcNow)
            await ClosePoll(night, poll);

        var spots = await db.Proposals.Where(p => p.PollId == poll.Id)
            .OrderBy(p => p.CreatedAt).ToListAsync();
        var counts = await db.Votes.Where(v => v.PollId == poll.Id)
            .GroupBy(v => v.ProposalId)
            .Select(g => new { Id = g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Id, x => x.N);
        var people = await db.Members.Where(m => m.NightId == night.Id)
            .ToDictionaryAsync(m => m.Id);
        var mine = await db.Votes.FindAsync(poll.Id, me.Id);

        return Ok(new
        {
            poll = new
            {
                poll.Id,
                status = poll.Status.ToString(),
                poll.ClosesAt,
                poll.WinnerProposalId,
                yourVote = mine?.ProposalId,
                spots = spots.Select(s => new
                {
                    s.Id, s.Name, s.Area, s.Note,
                    votes = counts.GetValueOrDefault(s.Id),
                    proposedBy = people.TryGetValue(s.ProposedByMemberId, out var who) ? who.Alias : null
                })
            }
        });
    }

    // POST /api/nights/{code}/votes : cast, or change, MY vote
    [Authorize]
    [HttpPost("{code}/votes")]
    public async Task<IActionResult> CastVote(string code, CastVoteRequest req)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });
        if (night.Status != NightStatus.Live)
            return BadRequest(new { error = "This night has ended." });

        var poll = await db.Polls.FirstOrDefaultAsync(p =>
            p.NightId == night.Id && p.Status == PollStatus.Open);
        if (poll is null) return BadRequest(new { error = "There is no open vote." });

        if (poll.ClosesAt <= DateTime.UtcNow)
        {
            await ClosePoll(night, poll);
            return BadRequest(new { error = "Voting has closed." });
        }

        var proposal = await db.Proposals.FirstOrDefaultAsync(p =>
            p.Id == req.ProposalId && p.PollId == poll.Id);
        if (proposal is null)
            return NotFound(new { error = "That spot is not in this vote." });

        // One vote per person: update it if it exists, otherwise create it
        var vote = await db.Votes.FindAsync(poll.Id, me.Id);
        var isChange = vote is not null;
        if (vote is null)
        {
            vote = new Vote { PollId = poll.Id, MemberId = me.Id, ProposalId = proposal.Id };
            db.Votes.Add(vote);
        }
        else
        {
            vote.ProposalId = proposal.Id;
            vote.UpdatedAt = DateTime.UtcNow;
        }

        db.Events.Add(new NightEvent
        {
            NightId = night.Id,
            MemberId = me.Id,
            Kind = isChange ? "vote_changed" : "vote_cast",
            PayloadJson = JsonSerializer.Serialize(new { spot = proposal.Name })
        });
        night.LastActivityAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var tally = await db.Votes.Where(v => v.PollId == poll.Id)
            .GroupBy(v => v.ProposalId)
            .Select(g => new { proposalId = g.Key, votes = g.Count() })
            .ToListAsync();

        await Notify(night.Id, isChange ? "vote_changed" : "vote_cast");
        return Ok(new { pollId = poll.Id, yourVote = proposal.Id, tally });
    }

    // POST /api/nights/{code}/poll/close : the host closes the vote now
    [Authorize]
    [HttpPost("{code}/poll/close")]
    public async Task<IActionResult> ClosePollNow(string code)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });
        if (me.Role != MemberRole.Host)
            return StatusCode(403, new { error = "Only the host can close the vote." });

        var poll = await db.Polls.FirstOrDefaultAsync(p =>
            p.NightId == night.Id && p.Status == PollStatus.Open);
        if (poll is null) return BadRequest(new { error = "There is no open vote." });

        var winner = await ClosePoll(night, poll);
        return Ok(new
        {
            status = "Closed",
            winner = winner is null ? null : new { winner.Id, winner.Name },
            spot = night.CurrentSpot
        });
    }

    // ================= STEP 7: safety, ending, cleanup =================

    // GET /api/nights/{code}/safety : who is home safe, who is still out
    [Authorize]
    [HttpGet("{code}/safety")]
    public async Task<IActionResult> Safety(string code)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });

        var members = await db.Members.Where(m => m.NightId == night.Id)
            .OrderBy(m => m.JoinedAt).ToListAsync();

        var home = members.Where(m => m.Status == MemberStatus.HomeSafe).ToList();
        var stillOut = members.Where(m => m.Status != MemberStatus.HomeSafe).ToList();

        return Ok(new
        {
            total = members.Count,
            homeCount = home.Count,
            everyoneHome = members.Count > 0 && stillOut.Count == 0,
            home = home.Select(m => new { m.Id, m.Alias, m.Icon, m.HomeAt }),
            stillOut = stillOut.Select(m => new { m.Id, m.Alias, m.Icon, status = m.Status.ToString() })
        });
    }

    // POST /api/nights/{code}/end : the host ends the night
    [Authorize]
    [HttpPost("{code}/end")]
    public async Task<IActionResult> EndNight(string code)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });
        if (me.Role != MemberRole.Host)
            return StatusCode(403, new { error = "Only the host can end the night." });
        if (night.Status == NightStatus.Ended)
            return BadRequest(new { error = "This night has already ended." });

        // Settle any vote that is still open, so the winner is recorded
        var poll = await db.Polls.FirstOrDefaultAsync(p =>
            p.NightId == night.Id && p.Status == PollStatus.Open);
        if (poll is not null) await ClosePoll(night, poll);

        night.Status = NightStatus.Ended;
        night.LastActivityAt = DateTime.UtcNow;
        db.Events.Add(new NightEvent { NightId = night.Id, MemberId = me.Id, Kind = "night_ended" });
        await db.SaveChangesAsync();

        var members = await db.Members.Where(m => m.NightId == night.Id).ToListAsync();
        await db.Locations.Where(l => l.NightId == night.Id).ExecuteDeleteAsync();
        await Notify(night.Id, "night_ended");
        return Ok(new
        {
            status = "Ended",
            homeCount = members.Count(m => m.Status == MemberStatus.HomeSafe),
            total = members.Count
        });
    }

    // ================= STEP 7D: opt-in location that expires =================

    // PUT /api/nights/{code}/location : share MY location (sending it IS the opt-in)
    [Authorize]
    [HttpPut("{code}/location")]
    public async Task<IActionResult> ShareLocation(string code, LocationRequest req)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });
        if (night.Status != NightStatus.Live)
            return BadRequest(new { error = "This night has ended." });
        if (me.Status == MemberStatus.HomeSafe)
            return BadRequest(new { error = "You are marked home safe, so location sharing is off." });
        if (!double.IsFinite(req.Lat) || !double.IsFinite(req.Lng) ||
            req.Lat is < -90 or > 90 || req.Lng is < -180 or > 180)
            return BadRequest(new { error = "That is not a valid location." });

        var loc = await db.Locations.FindAsync(me.Id);
        if (loc is null)
        {
            loc = new MemberLocation { MemberId = me.Id, NightId = night.Id };
            db.Locations.Add(loc);
        }
        loc.Lat = req.Lat;
        loc.Lng = req.Lng;
        loc.AccuracyM = req.AccuracyM is >= 0 ? req.AccuracyM : null;
        loc.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await Notify(night.Id, "location_updated");
        return Ok(new { sharing = true, expiresInSeconds = LocationLifetimeMinutes * 60 });
    }

    // DELETE /api/nights/{code}/location : stop sharing, and wipe my point
    [Authorize]
    [HttpDelete("{code}/location")]
    public async Task<IActionResult> StopSharing(string code)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });

        await db.Locations.Where(l => l.MemberId == me.Id).ExecuteDeleteAsync();
        await Notify(night.Id, "location_updated");
        return Ok(new { sharing = false });
    }

    // GET /api/nights/{code}/locations : who is sharing right now (members only)
    [Authorize]
    [HttpGet("{code}/locations")]
    public async Task<IActionResult> Locations(string code)
    {
        var (night, me) = await Resolve(code);
        if (night is null || me is null) return NotFound(new { error = "Night not found." });

        // Anything older than 15 minutes is treated as gone, even before the cleanup job runs
        var cutoff = DateTime.UtcNow.AddMinutes(-LocationLifetimeMinutes);
        var rows = new List<MemberLocation>();
        if (night.Status == NightStatus.Live)
            rows = await db.Locations.Where(l => l.NightId == night.Id && l.UpdatedAt > cutoff).ToListAsync();

        var names = await db.Members.Where(m => m.NightId == night.Id).ToDictionaryAsync(m => m.Id);

        return Ok(new
        {
            iAmSharing = rows.Any(l => l.MemberId == me.Id),
            lifetimeMinutes = LocationLifetimeMinutes,
            locations = rows.Select(l =>
            {
                names.TryGetValue(l.MemberId, out var p);
                return new
                {
                    memberId = l.MemberId,
                    alias = p?.Alias,
                    icon = p?.Icon,
                    lat = l.Lat,
                    lng = l.Lng,
                    accuracyM = l.AccuracyM,
                    updatedAt = l.UpdatedAt,
                    ageSeconds = (int)(DateTime.UtcNow - l.UpdatedAt).TotalSeconds
                };
            })
        });
    }

    // ================= helpers =================

    // Tells everyone in this night's room that something changed.
    // A failed signal must never break the request that caused it.
    private async Task Notify(Guid nightId, string kind)
    {
        try
        {
            await hub.Clients.Group(NightHub.Group(nightId)).SendAsync("nightChanged", new { kind });
        }
        catch { /* the next refetch will catch the phone up */ }
    }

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

    // Counts the votes, picks the winner, and closes the poll.
    // Returns the winning spot, or null if nobody voted.
    private async Task<Proposal?> ClosePoll(Night night, Poll poll)
    {
        var votes = await db.Votes.Where(v => v.PollId == poll.Id).ToListAsync();
        var spots = await db.Proposals.Where(p => p.PollId == poll.Id)
            .OrderBy(p => p.CreatedAt).ToListAsync();

        Proposal? winner = null;
        if (votes.Count > 0)
        {
            var counts = votes.GroupBy(v => v.ProposalId).ToDictionary(g => g.Key, g => g.Count());
            var top = counts.Values.Max();
            var leaders = spots.Where(s => counts.GetValueOrDefault(s.Id) == top).ToList();

            if (leaders.Count == 1)
            {
                winner = leaders[0];
            }
            else
            {
                // Tie: the host's vote decides if it is for a leader, otherwise the earliest spot
                var host = await db.Members.FirstOrDefaultAsync(m =>
                    m.NightId == night.Id && m.Role == MemberRole.Host);
                var hostVote = host is null ? null : votes.FirstOrDefault(v => v.MemberId == host.Id);
                winner = leaders.FirstOrDefault(s => s.Id == hostVote?.ProposalId) ?? leaders[0];
            }
        }

        poll.Status = PollStatus.Closed;
        poll.WinnerProposalId = winner?.Id;
        if (winner is not null) night.CurrentSpot = winner.Name;
        db.Events.Add(new NightEvent
        {
            NightId = night.Id,
            Kind = "poll_closed",
            PayloadJson = JsonSerializer.Serialize(new { spot = winner?.Name })
        });
        night.LastActivityAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await Notify(night.Id, "poll_closed");
        return winner;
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