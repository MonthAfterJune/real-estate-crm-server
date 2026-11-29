using CRM.Data;
using CRM.Models;
using CRM.Services.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CRM.Services;

public sealed record DocumentDownload(Stream Stream, string FileName, string ContentType);

public sealed class DocumentService(ApplicationDbContext db, StaffAccess access, Part01Workflow workflow, DocumentStorage storage) : IDocumentService
{
    private readonly AttachmentTargets _targets = new(db, access, workflow);
    private IQueryable<Document> Query()
    {
        var actor = access.ActorId; var manager = access.IsManager;
        return db.Documents.AsNoTracking().Where(d =>
            d.EntityType == "Contact" && db.Contacts.Any(c => c.Id == d.EntityId && (manager || c.OwnerId == actor))
            || d.EntityType == "Opportunity" && db.Opportunities.Any(o => o.Id == d.EntityId && (manager || o.AgentId == actor))
            || d.EntityType == "Property" && db.Properties.Any(p => p.Id == d.EntityId));
    }
    public async Task<IEnumerable<Document>> GetAllAsync(string? entityType, int? entityId, CancellationToken cancellationToken = default)
    {
        await _targets.ValidateFilter(entityType, entityId, cancellationToken);
        var query = Query();
        if (entityType is not null) query = query.Where(d => d.EntityType == entityType && d.EntityId == entityId);
        return await query.ToListAsync(cancellationToken);
    }
    public Task<Document?> GetByIdAsync(int id, CancellationToken cancellationToken = default) => Query().SingleOrDefaultAsync(d => d.Id == id, cancellationToken);

    public async Task<Document> UploadAsync(string entityType, int entityId, string category, StagedDocument file, CancellationToken cancellationToken = default)
    {
        if (category is not ("ID" or "Offer" or "Contract" or "Title" or "Photo" or "Other"))
            throw WorkflowException.Invalid("Category", "Choose a supported document category.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var target = await _targets.Discover(entityType, entityId, cancellationToken);
        await _targets.Lock(target, cancellationToken);
        await _targets.Fresh(target, true, cancellationToken);
        var document = new Document { EntityType = entityType, EntityId = entityId, Category = category,
            FileName = file.FileName, FilePath = file.Key, UploadedById = access.ActorId };
        db.Documents.Add(document);
        await db.SaveChangesAsync(cancellationToken);
        storage.Publish(file);
        file.RetainPublished = true; // Commit may succeed even if its acknowledgement fails.
        await transaction.CommitAsync(cancellationToken);
        return document;
    }

    private async Task<Document?> Locked(int id, Document preliminary, AttachmentTargets.Snapshot target, CancellationToken token)
    {
        await _targets.Lock(target, token);
        await db.Documents.Where(d => d.Id == id).ExecuteUpdateAsync(set => set.SetProperty(d => d.Category, d => d.Category), token);
        var fresh = await GetByIdAsync(id, token);
        if (fresh is null) return null;
        if (fresh.EntityType != preliminary.EntityType || fresh.EntityId != preliminary.EntityId)
            throw new WorkflowException(409, "The document target changed. Reload before trying again.");
        await _targets.Fresh(target, false, token);
        return fresh;
    }

    public async Task<DocumentDownload?> DownloadAsync(int id, CancellationToken cancellationToken = default)
    {
        var preliminary = await GetByIdAsync(id, cancellationToken);
        if (preliminary is null) return null;
        DocumentDownload? opened = null;
        try
        {
            return await workflow.Atomic(async () =>
            {
                var target = await _targets.Discover(preliminary.EntityType, preliminary.EntityId, cancellationToken);
                var fresh = await Locked(id, preliminary, target, cancellationToken);
                if (fresh is null) return null;
                opened = new DocumentDownload(storage.Open(fresh.FilePath), fresh.FileName, DocumentStorage.ContentType(fresh.FilePath));
                return opened;
            }, cancellationToken);
        }
        catch { opened?.Stream.Dispose(); throw; }
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var preliminary = await GetByIdAsync(id, cancellationToken);
        if (preliminary is null) return false;
        return await workflow.Atomic(async () =>
        {
            var target = await _targets.Discover(preliminary.EntityType, preliminary.EntityId, cancellationToken);
            var fresh = await Locked(id, preliminary, target, cancellationToken);
            if (fresh is null) return false;
            if (fresh.UploadedById != access.ActorId && !access.IsManager)
                throw new WorkflowException(403, "Only the uploader or Manager/Admin may delete this document.");
            if (fresh.EntityType == "Opportunity" && await db.Opportunities.AnyAsync(o => o.Id == fresh.EntityId && o.Status == "Won", cancellationToken))
                throw new WorkflowException(403, "Documents directly attached to a Won opportunity are retained.");
            workflow.Detach<Document>(id);
            (await db.Documents.SingleAsync(d => d.Id == id, cancellationToken)).IsDeleted = true;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }
}
