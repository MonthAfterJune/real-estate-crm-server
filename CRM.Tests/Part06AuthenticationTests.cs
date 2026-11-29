using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Data.Common;
using System.Security.Claims;
using CRM.Data;
using CRM.Models;
using CRM.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CRM.Tests;

public sealed partial class AuthenticationTests
{
    private async Task<int> Part06Agent(string email)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var user = new User { FullName = "Attachment Agent", Email = email, UserName = email, RoleId = 1 };
        Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<User>>().CreateAsync(user, Password)).Succeeded);
        return user.Id;
    }
    private async Task Part06Login(string email)
    {
        await Send("POST", "/api/auth/logout", csrf: await Csrf());
        Assert.Equal(200, (await Send("POST", "/api/auth/login", new { email, password = Password }, await Csrf())).Status);
    }
    private static byte[] Part06Pdf(int length = 64)
    {
        var bytes = Enumerable.Repeat((byte)' ', length).ToArray();
        Encoding.ASCII.GetBytes("%PDF-1.7\n").CopyTo(bytes, 0);
        Encoding.ASCII.GetBytes("\n%%EOF\n").CopyTo(bytes, bytes.Length - 7);
        return bytes;
    }
    private static byte[] Part06Docx(bool dtd = false)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string name, string text) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(text); }
            Entry("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            Entry("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            Entry("word/document.xml", (dtd ? "<!DOCTYPE document [<!ENTITY x SYSTEM 'file:///not-readable'>]>" : "") + "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p/></w:body></w:document>");
        }
        return memory.ToArray();
    }
    private async Task<TestResponse> Part06Upload(string type, int target, string category = "Other", byte[]? bytes = null,
        string filename = "contract.pdf", Dictionary<string, string>? extra = null, bool duplicateFile = false)
    {
        using var form = new MultipartFormDataContent("part06-" + Guid.NewGuid().ToString("N"));
        form.Add(new StringContent(type), "entityType"); form.Add(new StringContent(target.ToString()), "entityId"); form.Add(new StringContent(category), "category");
        if (extra is not null) foreach (var field in extra) form.Add(new StringContent(field.Value), field.Key);
        form.Add(new ByteArrayContent(bytes ?? Part06Pdf()), "file", filename);
        if (duplicateFile) form.Add(new ByteArrayContent(Part06Pdf()), "file", "second.pdf");
        return await Part06Raw("POST", "/api/Documents", await form.ReadAsByteArrayAsync(), form.Headers.ContentType!.ToString(), await Csrf());
    }
    private async Task<TestResponse> Part06Raw(string method, string path, byte[]? body = null, string? contentType = null, string? csrf = null)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = method; context.Request.Scheme = "https"; context.Request.Host = new HostString("localhost");
        var pathParts = path.Split('?', 2); context.Request.Path = pathParts[0]; if (pathParts.Length == 2) context.Request.QueryString = new QueryString("?" + pathParts[1]);
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback; context.Request.Headers.Accept = "application/json";
        context.Request.Headers.Cookie = string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}"));
        if (csrf is not null) context.Request.Headers["X-CSRF-TOKEN"] = csrf;
        await using var input = new MemoryStream(body ?? []); await using var output = new MemoryStream(); context.Response.Body = output;
        if (body is not null) { context.Request.Body = input; context.Request.ContentType = contentType; context.Request.ContentLength = body.Length; context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyFeature()); }
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>(); accessor.HttpContext = context;
        try { await _pipeline(context); } finally { accessor.HttpContext = null; }
        var cookies = context.Response.Headers.SetCookie.Select(c => c!).ToArray();
        foreach (var cookie in cookies) { var pair = cookie.Split(';', 2)[0].Split('=', 2); if (pair[1].Length == 0) _cookies.Remove(pair[0]); else _cookies[pair[0]] = pair[1]; }
        return new TestResponse(context.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()), cookies);
    }
    private async Task<TestResponse> Part06Note(int author, string type, int target, string body = "Original attachment note") =>
        await Send("POST", "/api/Notes", new { authorId = author, entityType = type, entityId = target, body }, await Csrf());
    private async Task<TestResponse> Part06EditNote(int id, int author, string type, int target, string body = "Edited attachment note") =>
        await Send("PUT", $"/api/Notes/{id}", new { authorId = author, entityType = type, entityId = target, body }, await Csrf());

    [Fact]
    public async Task Part06_note_targets_identity_window_correction_and_delete_rules()
    {
        var f = await Part02Fixture();
        foreach (var (type, id) in new[] { ("Contact", f.Buyer), ("Property", f.Property), ("Opportunity", f.Opportunity) })
        {
            var note = await Part06Note(f.Agent, type, id); Assert.Equal(201, note.Status); var noteId = note.Json.GetProperty("id").GetInt32();
            Assert.Equal(200, (await Part06EditNote(noteId, f.Agent, type, id)).Status);
            Assert.Equal(400, (await Part06EditNote(noteId, f.Agent + 100, type, id)).Status);
            Assert.Equal(400, (await Part06EditNote(noteId, f.Agent, "Contact", f.Seller)).Status);
            await using (var scope = _app.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Notes.Where(n => n.Id == noteId).ExecuteUpdateAsync(s => s.SetProperty(n => n.CreatedAt, DateTime.UtcNow.AddHours(-25)));
            Assert.Equal(409, (await Part06EditNote(noteId, f.Agent, type, id)).Status);
            Assert.Equal(201, (await Part06Note(f.Agent, type, id, "Correction as a new note")).Status);
            Assert.Equal(204, (await Send("DELETE", $"/api/Notes/{noteId}", csrf: await Csrf())).Status);
        }
        Assert.Equal(400, (await Part06Note(f.Agent, "Contact", f.Buyer, " ")).Status);
        var at = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(NoteService.WithinEditWindow(at, at.AddHours(24)));
        Assert.False(NoteService.WithinEditWindow(at, at.AddHours(24).AddTicks(1)));
    }

    [Fact]
    public async Task Part06_closed_note_append_and_delete_remain_allowed_but_body_edit_is_locked()
    {
        var f = await Part02Fixture(); Assert.Equal(200, (await Part02Move(f.Opportunity, f.Buyer, f.Property, f.Agent, 6)).Status);
        Assert.Equal(200, (await Part03Won(f.Opportunity, 100)).Status);
        foreach (var (type, id) in new[] { ("Opportunity", f.Opportunity), ("Property", f.Property) })
        {
            var note = await Part06Note(f.Agent, type, id); Assert.Equal(201, note.Status);
            var noteId = note.Json.GetProperty("id").GetInt32();
            Assert.Equal(409, (await Part06EditNote(noteId, f.Agent, type, id)).Status);
            await SignInWorkflowManager();
            Assert.Equal(409, (await Part06EditNote(noteId, f.Agent, type, id)).Status);
            Assert.Equal(204, (await Send("DELETE", $"/api/Notes/{noteId}", csrf: await Csrf())).Status);
            await Part06Login("taylor@example.com");
        }
    }

    [Fact]
    public async Task Part06_other_agent_can_read_property_attachments_but_cannot_append_or_delete_them()
    {
        var f = await Part02Fixture(); var note = await Part06Note(f.Agent, "Property", f.Property);
        var document = await Part06Upload("Property", f.Property); Assert.Equal(201, document.Status);
        var id = document.Json.GetProperty("id").GetInt32();
        await Part06Agent("part06-reader@example.com"); await Part06Login("part06-reader@example.com");
        var reader = (await Send("GET", "/api/auth/me")).Json.GetProperty("id").GetInt32();
        Assert.Equal(200, (await Send("GET", $"/api/Notes/{note.Json.GetProperty("id").GetInt32()}")).Status);
        Assert.Equal(200, (await Part06Raw("GET", $"/api/Documents/{id}/download")).Status);
        Assert.Equal(403, (await Part06Note(reader, "Property", f.Property)).Status);
        Assert.Equal(403, (await Part06Upload("Property", f.Property)).Status);
        Assert.Equal(403, (await Send("DELETE", $"/api/Documents/{id}", csrf: await Csrf())).Status);
        Assert.Equal(403, (await Part06EditNote(note.Json.GetProperty("id").GetInt32(), f.Agent, "Property", f.Property)).Status);
    }

    [Theory]
    [InlineData("ID")]
    [InlineData("Offer")]
    [InlineData("Contract")]
    [InlineData("Title")]
    [InlineData("Photo")]
    [InlineData("Other")]
    public async Task Part06_streaming_multipart_upload_download_metadata_and_soft_delete_retains_bytes(string category)
    {
        var actor = (await Register()).Json.GetProperty("id").GetInt32(); var contact = await WorkflowContact("document-target@example.com");
        Assert.False(Directory.Exists(_documentStorageRoot)); // Configuration/resolution never creates normal or test storage at startup.
        var bytes = Part06Pdf(); var uploaded = await Part06Upload("Contact", contact, category, bytes, "../contract.pdf"); Assert.Equal(201, uploaded.Status);
        Assert.Equal("contract.pdf", uploaded.Json.GetProperty("fileName").GetString()); Assert.Equal(actor, uploaded.Json.GetProperty("uploadedById").GetInt32());
        Assert.False(uploaded.Json.TryGetProperty("filePath", out _)); Assert.DoesNotContain(_documentStorageRoot, uploaded.Body);
        var id = uploaded.Json.GetProperty("id").GetInt32();
        var download = await Part06Raw("GET", $"/api/Documents/{id}/download"); Assert.Equal(200, download.Status); Assert.Equal(Encoding.UTF8.GetString(bytes), download.Body);
        Assert.Equal(405, (await Send("PUT", $"/api/Documents/{id}", new { category = "Other" }, await Csrf())).Status);
        Assert.Equal(204, (await Send("DELETE", $"/api/Documents/{id}", csrf: await Csrf())).Status);
        Assert.Equal(404, (await Part06Raw("GET", $"/api/Documents/{id}/download")).Status);
        Assert.Empty((await Send("GET", "/api/Documents")).Json.EnumerateArray());
        await using var scope = _app.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var retained = await db.Documents.IgnoreQueryFilters().SingleAsync(); Assert.True(retained.IsDeleted);
        Assert.True(File.Exists(scope.ServiceProvider.GetRequiredService<DocumentStorage>().Resolve(retained.FilePath)));
        Assert.Equal(400, (await Send("DELETE", $"/api/Contacts/{contact}", csrf: await Csrf())).Status);
    }

    [Fact]
    public async Task Part06_supported_content_formats_and_bounded_invalid_forms()
    {
        await Register(); var contact = await WorkflowContact("formats@example.com");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l9sAAAAASUVORK5CYII=");
        Assert.Equal(201, (await Part06Upload("Contact", contact, bytes: png, filename: "photo.png")).Status);
        Assert.Equal(201, (await Part06Upload("Contact", contact, bytes: [255, 216, 255, 0, 255, 217], filename: "photo.jpg")).Status);
        Assert.Equal(201, (await Part06Upload("Contact", contact, bytes: Part06Docx(), filename: "offer.docx")).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, bytes: Part06Docx(true), filename: "unsafe.docx")).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, bytes: Encoding.ASCII.GetBytes("unsupported renamed executable"), filename: "renamed.pdf")).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, bytes: [], filename: "empty.pdf")).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, filename: "unsupported.exe")).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, category: "Unlisted")).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, extra: new() { ["uploadedById"] = "999" })).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, extra: new() { ["entityType"] = "Property" })).Status);
        Assert.Equal(400, (await Part06Upload("Contact", contact, duplicateFile: true)).Status);
        Assert.Equal(3, Directory.GetFiles(_documentStorageRoot).Length); // No staged orphan from any rejected form.
    }

    [Fact]
    public async Task Part06_size_limit_is_actual_inclusive_bytes_and_metadata_failure_cleans_owned_stage()
    {
        await Register(); var contact = await WorkflowContact("size-limit@example.com");
        Assert.Equal(201, (await Part06Upload("Contact", contact, bytes: Part06Pdf(10_000_000))).Status);
        Assert.Equal(413, (await Part06Upload("Contact", contact, bytes: Part06Pdf(10_000_001))).Status);
        await using (var scope = _app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_document_metadata BEFORE INSERT ON "Documents" BEGIN SELECT RAISE(ABORT, 'fixture document failure'); END;
                """);
        Assert.Equal(500, (await Part06Upload("Contact", contact)).Status);
        Assert.Single(Directory.GetFiles(_documentStorageRoot));
        await using var verify = _app.Services.CreateAsyncScope(); Assert.Single(await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Documents.ToListAsync());
    }

    [Fact]
    public async Task Part06_direct_won_documents_allow_upload_but_forbid_deletion_and_related_documents_stay_ordinary()
    {
        var f = await Part02Fixture(); var before = await Part06Upload("Opportunity", f.Opportunity); Assert.Equal(201, before.Status);
        Assert.Equal(200, (await Part02Move(f.Opportunity, f.Buyer, f.Property, f.Agent, 6)).Status); Assert.Equal(200, (await Part03Won(f.Opportunity, 100)).Status);
        var after = await Part06Upload("Opportunity", f.Opportunity); Assert.Equal(201, after.Status);
        await SignInWorkflowManager();
        foreach (var doc in new[] { before, after }) Assert.Equal(403, (await Send("DELETE", $"/api/Documents/{doc.Json.GetProperty("id").GetInt32()}", csrf: await Csrf())).Status);
        var related = await Part06Upload("Property", f.Property); Assert.Equal(201, related.Status);
        Assert.Equal(204, (await Send("DELETE", $"/api/Documents/{related.Json.GetProperty("id").GetInt32()}", csrf: await Csrf())).Status);
        Assert.Equal(3, Directory.GetFiles(_documentStorageRoot).Length);
    }

    [Fact]
    public async Task Part06_filters_hidden_targets_and_missing_bytes_never_expose_managed_paths()
    {
        var first = (await Register()).Json.GetProperty("id").GetInt32(); var contact = await WorkflowContact("private-document@example.com");
        var note = await Part06Note(first, "Contact", contact); var document = await Part06Upload("Contact", contact); Assert.Equal(201, document.Status);
        var id = document.Json.GetProperty("id").GetInt32();
        Assert.Equal(400, (await Part06Raw("GET", "/api/Documents?entityType=Contact")).Status);
        Assert.Equal(200, (await Part06Raw("GET", $"/api/Documents?entityType=Contact&entityId={contact}")).Status);
        Assert.Equal(400, (await Part06Raw("GET", "/api/Notes?entityType=Unknown&entityId=1")).Status);
        await Part06Agent("hidden-document-reader@example.com"); await Part06Login("hidden-document-reader@example.com");
        Assert.Equal(404, (await Send("GET", $"/api/Documents/{id}")).Status);
        Assert.Equal(404, (await Part06Raw("GET", $"/api/Documents/{id}/download")).Status);
        Assert.Equal(404, (await Send("GET", $"/api/Notes/{note.Json.GetProperty("id").GetInt32()}")).Status);
        Assert.Equal(404, (await Part06Raw("GET", $"/api/Documents?entityType=Contact&entityId={contact}")).Status);
        await Part06Login("taylor@example.com");
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var record = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Documents.SingleAsync();
            File.Delete(scope.ServiceProvider.GetRequiredService<DocumentStorage>().Resolve(record.FilePath));
        }
        var missing = await Part06Raw("GET", $"/api/Documents/{id}/download"); Assert.Equal(404, missing.Status); Assert.DoesNotContain(_documentStorageRoot, missing.Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Part06_truncated_multipart_is_controlled_and_leaves_no_attachment(bool truncatedHeaders)
    {
        await Register(); var contact = await WorkflowContact("truncated-upload@example.com");
        var body = Encoding.UTF8.GetBytes($"--cut\r\nContent-Disposition: form-data; name=\"entityType\"\r\n\r\nContact\r\n--cut\r\nContent-Disposition: form-data; name=\"entityId\"\r\n\r\n{contact}\r\n--cut\r\nContent-Disposition: form-data; name=\"category\"\r\n\r\nOther\r\n--cut\r\nContent-Disposition: form-data; name=\"file\"; filename=\"cut.pdf\"\r\nContent-Type: application/pdf\r\n\r\n%PDF-1.7\n%%EOF\n");
        if (truncatedHeaders) body = Encoding.UTF8.GetBytes("--cut\r\nContent-Disposition: form-data; name=\"entityType\"");
        Assert.Equal(400, (await Part06Raw("POST", "/api/Documents", body, "multipart/form-data; boundary=cut", await Csrf())).Status);
        Assert.Empty((await Send("GET", "/api/Documents")).Json.EnumerateArray());
        Assert.True(!Directory.Exists(_documentStorageRoot) || Directory.GetFiles(_documentStorageRoot).Length == 0);
    }

    [Fact]
    public async Task Part06_unknown_commit_acknowledgement_retains_published_committed_bytes()
    {
        var actor = (await Register()).Json.GetProperty("id").GetInt32(); var contact = await WorkflowContact("unknown-commit@example.com");
        await using var scope = _app.Services.CreateAsyncScope(); var storage = scope.ServiceProvider.GetRequiredService<DocumentStorage>();
        using var staged = await storage.StageAsync(new MemoryStream(Part06Pdf()), "retained.pdf", default);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).AddInterceptors(new FailedCommitAcknowledgement()).Options;
        await using var db = new ApplicationDbContext(options);
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, actor.ToString()), new Claim(ClaimTypes.Role, "agent")], "fixture")) };
        try
        {
            var access = new StaffAccess(db, accessor); var workflow = new Part01Workflow(db, access);
            await Assert.ThrowsAsync<IOException>(() => new DocumentService(db, access, workflow, storage).UploadAsync("Contact", contact, "Other", staged));
        }
        finally { accessor.HttpContext = null; }
        staged.Dispose();
        Assert.True(File.Exists(storage.Resolve(staged.Key)));
        Assert.Single(await db.Documents.AsNoTracking().ToListAsync());
    }

    private sealed class FailedCommitAcknowledgement : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            throw new IOException("Fixture lost commit acknowledgement after the real SQLite commit.");
    }
}
