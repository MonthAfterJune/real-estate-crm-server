using CRM.Data;
using CRM.Models;
using Microsoft.EntityFrameworkCore;

namespace CRM.Services;

public sealed class AttachmentTargets(ApplicationDbContext db, StaffAccess access, Part01Workflow workflow)
{
    public sealed record Snapshot(string EntityType, int EntityId, int? PropertyId, int? OpportunityId, int ContactId);

    public async Task<Snapshot> Discover(string type, int id, CancellationToken token)
    {
        Validate(type, id);
        return type switch
        {
            "Contact" => await db.Contacts.AnyAsync(c => c.Id == id, token)
                ? new(type, id, null, null, id) : throw Missing(),
            "Property" => await Property(id, token),
            "Opportunity" => await Opportunity(id, token),
            _ => throw WorkflowException.Invalid("EntityType", "Choose Contact, Property or Opportunity.")
        };
    }

    private async Task<Snapshot> Property(int id, CancellationToken token)
    {
        var property = await db.Properties.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, token) ?? throw Missing();
        return new("Property", id, id, null, property.SellerContactId);
    }
    private async Task<Snapshot> Opportunity(int id, CancellationToken token)
    {
        var opportunity = await db.Opportunities.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, token) ?? throw Missing();
        return new("Opportunity", id, opportunity.PropertyId, id, opportunity.BuyerContactId);
    }
    public async Task Lock(Snapshot snapshot, CancellationToken token)
    {
        if (snapshot.PropertyId is int property) await workflow.LockProperty(property, token);
        if (snapshot.OpportunityId is int opportunity) await workflow.LockOpportunity(opportunity, token);
        await workflow.LockContacts([snapshot.ContactId], token);
    }
    public async Task Fresh(Snapshot snapshot, bool append, CancellationToken token)
    {
        if (snapshot != await Discover(snapshot.EntityType, snapshot.EntityId, token))
            throw new WorkflowException(409, "The attachment target changed while saving. Reload before trying again.");
        if (!await access.TargetVisible(snapshot.EntityType, snapshot.EntityId, token)) throw Missing();
        if (append && snapshot.EntityType == "Property"
            && !await db.Properties.AnyAsync(p => p.Id == snapshot.EntityId && (access.IsManager || p.ListingAgentId == access.ActorId), token))
            throw new WorkflowException(403, "Only the listing Agent or Manager/Admin may add attachments to this property.");
    }
    public Task<bool> Editable(Snapshot snapshot, CancellationToken token) => snapshot.EntityType switch
    {
        "Contact" => access.ContactVisible(snapshot.EntityId, token),
        "Opportunity" => db.Opportunities.AnyAsync(o => o.Id == snapshot.EntityId && o.Status == "Open" && (access.IsManager || o.AgentId == access.ActorId), token),
        "Property" => db.Properties.AnyAsync(p => p.Id == snapshot.EntityId && (p.Status == "Draft" || p.Status == "Available" || p.Status == "Withdrawn")
            && (access.IsManager || p.ListingAgentId == access.ActorId), token),
        _ => Task.FromResult(false)
    };
    public async Task ValidateFilter(string? type, int? id, CancellationToken token)
    {
        if (type is null && id is null) return;
        if (type is null || id is null) throw WorkflowException.Invalid("EntityType", "Supply both entityType and entityId.");
        Validate(type, id.Value);
        if (!await access.TargetVisible(type, id.Value, token)) throw Missing();
    }
    public static void Validate(string type, int id)
    {
        if (type is not ("Contact" or "Property" or "Opportunity"))
            throw WorkflowException.Invalid("EntityType", "Choose Contact, Property or Opportunity.");
        if (id <= 0) throw WorkflowException.Invalid("EntityId", "Choose an existing target.");
    }
    private static WorkflowException Missing() => new(404, "The attachment target is unavailable.");
}
