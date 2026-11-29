using System.Globalization;
using System.Text;
using AutoMapper;
using CRM.DTOs.Responses;
using CRM.Services;
using CRM.Services.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace CRM.Controllers;

[Authorize(Roles = "agent,manager,admin")]
[ApiController]
[Route("api/[controller]")]
public sealed class DocumentsController(IDocumentService service, DocumentStorage storage, IMapper mapper) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IEnumerable<DocumentResponse>>> GetAll(CancellationToken token, [FromQuery] string? entityType = null, [FromQuery] int? entityId = null) =>
        Ok(mapper.Map<IEnumerable<DocumentResponse>>(await service.GetAllAsync(entityType, entityId, token)));

    [HttpGet("{id}")]
    public async Task<ActionResult<DocumentResponse>> GetById(int id, CancellationToken token)
    {
        var document = await service.GetByIdAsync(id, token);
        return document is null ? NotFound() : Ok(mapper.Map<DocumentResponse>(document));
    }

    [HttpPost]
    [StreamingMultipart]
    [RequestSizeLimit(10_100_000)]
    public async Task<ActionResult<DocumentResponse>> Post(CancellationToken token)
    {
        using var upload = await ReadUpload(token);
        var document = await service.UploadAsync(upload.EntityType, upload.EntityId, upload.Category, upload.File, token);
        return CreatedAtAction(nameof(GetById), new { id = document.Id }, mapper.Map<DocumentResponse>(document));
    }

    [HttpGet("{id}/download")]
    public async Task<IActionResult> Download(int id, CancellationToken token)
    {
        var download = await service.DownloadAsync(id, token);
        if (download is null) return NotFound();
        Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        return File(download.Stream, download.ContentType, download.FileName);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id, CancellationToken token) =>
        await service.DeleteAsync(id, token) ? NoContent() : NotFound();

    private sealed record Upload(string EntityType, int EntityId, string Category, StagedDocument File) : IDisposable
    { public void Dispose() => File.Dispose(); }

    private async Task<Upload> ReadUpload(CancellationToken token)
    {
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType) || !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw WorkflowException.Invalid("File", "Use multipart/form-data with exactly one file.");
        var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 128) throw WorkflowException.Invalid("File", "Invalid multipart boundary.");
        var reader = new MultipartReader(boundary, Request.Body) { HeadersCountLimit = 16, HeadersLengthLimit = 16384, BodyLengthLimit = DocumentStorage.MaximumBytes + 65536 };
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        StagedDocument? file = null;
        try
        {
            while (await reader.ReadNextSectionAsync(token) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || disposition.DispositionType != "form-data")
                    throw WorkflowException.Invalid("File", "Invalid multipart form section.");
                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                {
                    if (name != "file" || file is not null) throw WorkflowException.Invalid("File", "Supply exactly one file and no unexpected file fields.");
                    var filename = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? string.Empty;
                    file = await storage.StageAsync(section.Body, filename, token);
                }
                else
                {
                    if (name is not ("entityType" or "entityId" or "category") || fields.ContainsKey(name))
                        throw WorkflowException.Invalid("File", "Unexpected or duplicate multipart field.");
                    using var text = new StreamReader(section.Body, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                    var value = new StringBuilder(); var buffer = new char[256]; int read;
                    while ((read = await text.ReadAsync(buffer.AsMemory(), token)) > 0)
                    {
                        if (value.Length + read > 1024) throw WorkflowException.Invalid(name, "The form field is too long.");
                        value.Append(buffer, 0, read);
                    }
                    fields.Add(name, value.ToString());
                }
            }
            if (file is null || fields.Count != 3 || !fields.TryGetValue("entityType", out var entityType) || !fields.TryGetValue("category", out var category)
                || !fields.TryGetValue("entityId", out var rawId) || !int.TryParse(rawId, NumberStyles.None, CultureInfo.InvariantCulture, out var entityId))
                throw WorkflowException.Invalid("File", "Supply entityType, entityId, category and exactly one file.");
            return new Upload(entityType, entityId, category, file);
        }
        catch (Exception error)
        {
            file?.Dispose();
            // Storage read/write failures are already classified as WorkflowException
            // by storage; only request parser/transport IO is classified here.
            if (error is InvalidDataException or DecoderFallbackException or IOException) throw WorkflowException.Invalid("File", "The multipart form could not be processed.");
            throw;
        }
    }
}

// MVC otherwise evaluates form value providers even for the CancellationToken
// parameter, consuming the body before MultipartReader can stream it.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class StreamingMultipartAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        context.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
    }
    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
