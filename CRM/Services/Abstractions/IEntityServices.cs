using CRM.Models;
using CRM.Services.Abstractions;

namespace CRM.Services.Abstractions;

public interface IRoleService : ICrudService<Role>
{
}

public interface IUserService : ICrudService<User>
{
}

public interface IContactService : ICrudService<Contact>
{
}

public interface IPipelineStageService : ICrudService<PipelineStage>
{
}

public interface IOpportunityService : ICrudService<Opportunity>
{
    Task<Opportunity?> MarkWonAsync(int id, decimal finalPrice, CancellationToken cancellationToken = default);
    Task<Opportunity?> MarkLostAsync(int id, string lostReason, CancellationToken cancellationToken = default);
    Task<Opportunity?> SetCommissionRateAsync(int id, decimal commissionRate, CancellationToken cancellationToken = default);
    Task<Opportunity?> ReopenAsync(int id, string reason, CancellationToken cancellationToken = default);
}

public interface IActivityService : ICrudService<Activity>
{
    Task<CRM.DTOs.Responses.ActivityFollowUpResponse> GetFollowUpAsync(CancellationToken cancellationToken = default);
}

public interface INoteService : ICrudService<Note>
{
    Task<IEnumerable<Note>> GetForTargetAsync(string? entityType, int? entityId, CancellationToken cancellationToken = default);
}

public interface IPropertyService : ICrudService<Property>
{
}

public interface IDocumentService
{
    Task<IEnumerable<Document>> GetAllAsync(string? entityType, int? entityId, CancellationToken cancellationToken = default);
    Task<Document?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<Document> UploadAsync(string entityType, int entityId, string category, CRM.Services.StagedDocument file, CancellationToken cancellationToken = default);
    Task<CRM.Services.DocumentDownload?> DownloadAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default);
}

