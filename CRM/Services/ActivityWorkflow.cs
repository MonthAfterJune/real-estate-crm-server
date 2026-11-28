using CRM.Data;
using CRM.DTOs.Responses;
using CRM.Models;
using Microsoft.EntityFrameworkCore;

namespace CRM.Services;

internal static class ActivityReads
{
    public static IQueryable<Activity> Visible(ApplicationDbContext db, StaffAccess access)
    {
        var actor = access.ActorId; var manager = access.IsManager;
        return db.Activities.AsNoTracking().Where(a => a.IsSystemGenerated
            ? manager || a.OpportunityId != null && db.Opportunities.Any(o => o.Id == a.OpportunityId && o.AgentId == actor)
                || a.OpportunityId == null && db.Contacts.Any(c => c.Id == a.ContactId && c.OwnerId == actor) && (a.CreatedById == actor || a.UserId == actor)
            : (manager || a.CreatedById == actor || a.UserId == actor)
                && (a.OpportunityId != null
                    ? db.Opportunities.Any(o => o.Id == a.OpportunityId && (manager || o.AgentId == actor)
                        && o.BuyerContactId == a.ContactId && (a.PropertyId == null || a.PropertyId == o.PropertyId))
                    : db.Contacts.Any(c => c.Id == a.ContactId && (manager || c.OwnerId == actor))
                        && (a.PropertyId == null || db.Properties.Any(p => p.Id == a.PropertyId && p.SellerContactId == a.ContactId))));
    }
}

// Discovery is intentionally separate from fresh checks: no earlier parent lock
// may be acquired after an Activity lock if an association changes while waiting.
internal sealed class ActivityMutation(ApplicationDbContext db, StaffAccess access, Part01Workflow workflow)
{
    internal sealed record Target(int ContactId, int? OpportunityId, int? PropertyId, int? BuyerId, int? OpportunityPropertyId, int? SellerId)
    {
        public IEnumerable<int> Properties => new[] { PropertyId, OpportunityPropertyId }.OfType<int>();
        public IEnumerable<int> Contacts => new[] { (int?)ContactId, BuyerId, SellerId }.OfType<int>();
    }

    public async Task<Target> Discover(Activity activity, CancellationToken token)
    {
        if (activity.ContactId <= 0 || !await db.Contacts.AnyAsync(c => c.Id == activity.ContactId, token))
            throw WorkflowException.Invalid(nameof(Activity.ContactId), "Choose an existing contact.");
        int? buyer = null, opportunityProperty = null, seller = null;
        if (activity.OpportunityId is int opportunityId)
        {
            var opportunity = await db.Opportunities.AsNoTracking().SingleOrDefaultAsync(o => o.Id == opportunityId, token)
                ?? throw WorkflowException.Invalid(nameof(Activity.OpportunityId), "Choose an existing opportunity.");
            buyer = opportunity.BuyerContactId; opportunityProperty = opportunity.PropertyId;
        }
        if (activity.PropertyId is int propertyId)
        {
            var property = await db.Properties.AsNoTracking().SingleOrDefaultAsync(p => p.Id == propertyId, token)
                ?? throw WorkflowException.Invalid(nameof(Activity.PropertyId), "Choose an existing property.");
            if (activity.OpportunityId is null) seller = property.SellerContactId;
        }
        return new Target(activity.ContactId, activity.OpportunityId, activity.PropertyId, buyer, opportunityProperty, seller);
    }

    public async Task Lock(IEnumerable<Target> targets, int? activityId, CancellationToken token)
    {
        var snapshots = targets.ToArray();
        foreach (var id in snapshots.SelectMany(t => t.Properties).Distinct().Order()) await workflow.LockProperty(id, token);
        foreach (var id in snapshots.Select(t => t.OpportunityId).OfType<int>().Distinct().Order()) await workflow.LockOpportunity(id, token);
        await workflow.LockContacts(snapshots.SelectMany(t => t.Contacts), token);
        if (activityId is int activity) await workflow.LockActivity(activity, token);
    }

    public async Task FreshTarget(Activity entity, Target discovered, CancellationToken token)
    {
        var fresh = await Discover(entity, token);
        if (fresh != discovered) throw Conflict();
        if (fresh.OpportunityId is not null)
        {
            if (entity.ContactId != fresh.BuyerId)
                throw WorkflowException.Invalid(nameof(Activity.ContactId), "The contact must be the opportunity buyer.");
            if (entity.PropertyId is not null && entity.PropertyId != fresh.OpportunityPropertyId)
                throw WorkflowException.Invalid(nameof(Activity.PropertyId), "The property must match the opportunity.");
            entity.PropertyId = fresh.OpportunityPropertyId;
        }
        else if (fresh.PropertyId is not null && entity.ContactId != fresh.SellerId)
            throw WorkflowException.Invalid(nameof(Activity.ContactId), "A property-only activity uses its seller contact.");
        if (!await access.ActivityTargetVisible(entity, token))
            throw WorkflowException.Invalid(nameof(Activity.ContactId), "Choose a visible activity target.");
    }

    public async Task AssertUnchanged(Activity entity, Target discovered, CancellationToken token)
    {
        if (await Discover(entity, token) != discovered) throw Conflict();
    }

    public async Task Validate(Activity entity, Activity? previous, CancellationToken token)
    {
        if (entity.IsSystemGenerated || entity.Type is "System" or "Stage Change" || entity.FromStageId is not null || entity.ToStageId is not null)
            throw new WorkflowException(403, "Generated history cannot be authored or changed manually.");
        if (entity.Type is not ("Call" or "Email" or "Meeting" or "Viewing" or "Task"))
            throw WorkflowException.Invalid(nameof(Activity.Type), "Choose a supported activity type.");
        if (string.IsNullOrWhiteSpace(entity.Subject) || entity.Subject.Length > 200)
            throw WorkflowException.Invalid(nameof(Activity.Subject), "Provide a subject of at most 200 characters.");
        if (entity.ScheduledAt is null && entity.CompletedAt is null)
            throw WorkflowException.Invalid(nameof(Activity.ScheduledAt), "Choose a scheduled or completed time.");
        if (entity.ScheduledAt == default(DateTime) || entity.CompletedAt == default(DateTime)
            || entity.ScheduledAt is { Kind: not DateTimeKind.Utc } || entity.CompletedAt is { Kind: not DateTimeKind.Utc })
            throw WorkflowException.Invalid(nameof(Activity.CompletedAt), "Use valid UTC timestamps (ending in Z).");
        if (entity.Type == "Viewing" && entity.OpportunityId is null)
            throw WorkflowException.Invalid(nameof(Activity.OpportunityId), "A Viewing requires an opportunity.");
        if (previous is null || entity.UserId != previous.UserId)
            await access.ActiveAgent(entity.UserId, nameof(Activity.UserId), token);
        else if (!await db.Users.AnyAsync(u => u.Id == entity.UserId, token))
            throw WorkflowException.Invalid(nameof(Activity.UserId), "Choose an existing responsible user.");
    }

    public static bool SameReferences(Activity left, Activity right) => left.ContactId == right.ContactId
        && left.PropertyId == right.PropertyId && left.OpportunityId == right.OpportunityId;
    public static bool SameMetadata(Activity left, Activity right) => SameReferences(left, right)
        && left.Type == right.Type && left.Subject == right.Subject && left.Details == right.Details
        && left.UserId == right.UserId && left.ScheduledAt == right.ScheduledAt;
    public static WorkflowException Conflict() => new(409, "An activity target changed while saving. Reload before trying again.");
}

public sealed class ActivityFollowUpProjection(ApplicationDbContext db, StaffAccess access)
{
    // Explicit asOf keeps elapsed-day boundary tests deterministic; the HTTP
    // service captures its own UTC instant and exposes no caller-controlled clock.
    public async Task<ActivityFollowUpResponse> ReadAsync(DateTime asOfUtc, CancellationToken token = default)
    {
        var actor = access.ActorId; var manager = access.IsManager;
        var contacts = await db.Contacts.AsNoTracking().Where(c => manager || c.OwnerId == actor)
            .Select(c => new { c.Id, c.OwnerId, c.IsManuallyInactive, c.CreatedAt,
                Last = db.Activities.Where(a => a.ContactId == c.Id).Max(a => a.CompletedAt) }).ToListAsync(token);
        var opportunities = await db.Opportunities.AsNoTracking().Where(o => manager || o.AgentId == actor)
            .Select(o => new { o.Id, o.Status, o.CreatedAt,
                Last = db.Activities.Where(a => a.OpportunityId == o.Id).Max(a => a.CompletedAt) }).ToListAsync(token);
        var pending = await ActivityReads.Visible(db, access).Where(a => !a.IsSystemGenerated && a.UserId == actor
            && a.CompletedAt == null && a.ScheduledAt != null).OrderBy(a => a.ScheduledAt).ThenBy(a => a.Id)
            .Select(a => new ActivityResponse { Id = a.Id, Type = a.Type, Subject = a.Subject, Details = a.Details,
                ContactId = a.ContactId, OpportunityId = a.OpportunityId, PropertyId = a.PropertyId,
                UserId = a.UserId, CreatedById = a.CreatedById, IsSystemGenerated = a.IsSystemGenerated,
                FromStageId = a.FromStageId, ToStageId = a.ToStageId, ScheduledAt = a.ScheduledAt, CompletedAt = a.CompletedAt,
                CreatedAt = a.CreatedAt, UpdatedAt = a.UpdatedAt, IsDeleted = a.IsDeleted }).ToListAsync(token);
        foreach (var activity in pending)
        {
            activity.ScheduledAt = Utc(activity.ScheduledAt);
            activity.CompletedAt = Utc(activity.CompletedAt);
            activity.CreatedAt = Utc(activity.CreatedAt);
            activity.UpdatedAt = Utc(activity.UpdatedAt);
        }
        return new ActivityFollowUpResponse
        {
            AsOfUtc = asOfUtc,
            ContactFollowUps = contacts.Select(c => new ContactFollowUpResponse { ContactId = c.Id,
                LastCompletedActivityAt = Utc(c.Last), ReferenceAt = Utc(c.Last ?? c.CreatedAt),
                InactivitySuggested = c.OwnerId == actor && !c.IsManuallyInactive && (c.Last ?? c.CreatedAt) <= asOfUtc.AddDays(-90) }).ToList(),
            OpportunityFollowUps = opportunities.Select(o => new OpportunityFollowUpResponse { OpportunityId = o.Id,
                LastCompletedActivityAt = Utc(o.Last), ReferenceAt = Utc(o.Last ?? o.CreatedAt),
                IsStale = o.Status == "Open" && (o.Last ?? o.CreatedAt) <= asOfUtc.AddDays(-14) }).ToList(),
            OverdueActivities = pending.Where(a => a.ScheduledAt < asOfUtc).ToList(),
            UpcomingActivities = pending.Where(a => a.ScheduledAt >= asOfUtc).ToList()
        };
    }
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? value) => value.HasValue ? Utc(value.Value) : null;
}
