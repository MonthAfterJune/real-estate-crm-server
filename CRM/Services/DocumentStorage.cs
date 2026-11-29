using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace CRM.Services;

public sealed class DocumentStorage(IConfiguration configuration, ILogger<DocumentStorage> logger)
{
    public const long MaximumBytes = 10_000_000;
    private static readonly HashSet<string> Extensions = [".pdf", ".jpg", ".jpeg", ".png", ".docx"];
    public string RootPath
    {
        get
        {
            var configured = configuration["DocumentStorage:RootPath"];
            if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured)) throw Unavailable();
            try { var root = Path.GetFullPath(configured); NoLinks(root); return root; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { throw Unavailable(); }
        }
    }
    public async Task<StagedDocument> StageAsync(Stream input, string suppliedName, CancellationToken token)
    {
        var fileName = SafeName(suppliedName);
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (!Extensions.Contains(extension)) throw InvalidFile();
        var root = RootPath;
        try { Directory.CreateDirectory(root); NoLinks(root); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw Unavailable(); }
        var stage = Path.Combine(root, Guid.NewGuid().ToString("N") + ".stage");
        var key = Guid.NewGuid().ToString("N") + (extension == ".jpeg" ? ".jpg" : extension);
        var owned = new StagedDocument(stage, Resolve(key), key, fileName, logger);
        try
        {
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                owned.StageCreated = true;
                var buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long count = 0;
                    while (true)
                    {
                        int read;
                        try { read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, MaximumBytes - count + 1)), token); }
                        catch (IOException) { throw WorkflowException.Invalid("File", "The upload stream is incomplete or malformed."); }
                        if (read == 0) break;
                        count += read;
                        if (count > MaximumBytes) throw new WorkflowException(413, "The file exceeds the 10,000,000-byte maximum.", "File");
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                    }
                    if (count == 0) throw WorkflowException.Invalid("File", "Choose a nonempty supported file.");
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            await DocumentFormats.ValidateAsync(stage, extension, token);
            return owned;
        }
        catch (Exception error)
        {
            owned.Dispose();
            if (error is IOException or UnauthorizedAccessException) throw Unavailable();
            throw;
        }
    }
    public void Publish(StagedDocument file)
    {
        // Revalidate trusted root boundaries immediately before the create-new move.
        if (!string.Equals(file.FinalPath, Resolve(file.Key), StringComparison.OrdinalIgnoreCase)) throw Unavailable();
        try { File.Move(file.StagePath, file.FinalPath, overwrite: false); file.Published = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw Unavailable(); }
    }
    public Stream Open(string key)
    {
        var path = Resolve(key);
        try
        {
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw Unavailable();
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException) { throw new WorkflowException(404, "The document's managed bytes are unavailable."); }
        catch (DirectoryNotFoundException) { throw new WorkflowException(404, "The document's managed bytes are unavailable."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw Unavailable(); }
    }
    public string Resolve(string key)
    {
        var extension = Path.GetExtension(key).ToLowerInvariant();
        if (!Extensions.Contains(extension) || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(key), "N", out _)
            || Path.GetFileName(key) != key || key.Contains('/') || key.Contains('\\')) throw Unavailable();
        var root = RootPath;
        var path = Path.GetFullPath(Path.Combine(root, key));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw Unavailable();
        return path;
    }
    public static string ContentType(string key) => Path.GetExtension(key).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document", _ => throw Unavailable()
    };
    private static string SafeName(string value)
    {
        var name = Path.GetFileName(value.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl))
            throw WorkflowException.Invalid("File", "Provide a safe filename of at most 255 characters.");
        return name;
    }
    private static void NoLinks(string absolute)
    {
        for (var directory = new DirectoryInfo(absolute); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0) throw Unavailable();
    }
    private static WorkflowException Unavailable() => new(503, "Private document storage is unavailable.");
    internal static WorkflowException InvalidFile() => WorkflowException.Invalid("File", "The file content must match a supported PDF, JPG, PNG or DOCX format.");
}

public sealed class StagedDocument(string stagePath, string finalPath, string key, string fileName, ILogger logger) : IDisposable
{
    internal string StagePath { get; } = stagePath;
    internal string FinalPath { get; } = finalPath;
    public string Key { get; } = key;
    public string FileName { get; } = fileName;
    internal bool StageCreated { get; set; }
    internal bool Published { get; set; }
    // Set immediately before CommitAsync. Unknown commit outcomes must retain bytes.
    internal bool RetainPublished { get; set; }
    public void Dispose()
    {
        if (StageCreated) Remove(StagePath);
        if (Published && !RetainPublished) Remove(FinalPath);
    }
    private void Remove(string ownedPath)
    {
        try { File.Delete(ownedPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { logger.LogWarning(error, "Could not clean up a request-owned document staging file."); }
    }
}

internal static class DocumentFormats
{
    public static async Task ValidateAsync(string path, string extension, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        try
        {
            var valid = extension switch
            {
                ".pdf" => await Pdf(stream, token), ".jpg" or ".jpeg" => await Jpeg(stream, token),
                ".png" => await Png(stream, token), ".docx" => Docx(stream, token), _ => false
            };
            if (!valid) throw DocumentStorage.InvalidFile();
        }
        catch (Exception error) when (error is InvalidDataException or XmlException or EndOfStreamException or OverflowException)
        { throw DocumentStorage.InvalidFile(); }
    }
    private static async Task<bool> Pdf(Stream stream, CancellationToken token)
    {
        if (stream.Length < 13) return false;
        var header = new byte[8]; await stream.ReadExactlyAsync(header, token);
        if (Encoding.ASCII.GetString(header, 0, 5) != "%PDF-" || header[6] != '.'
            || !(header[5] == '1' && header[7] is >= (byte)'0' and <= (byte)'7' || header[5] == '2' && header[7] == '0')) return false;
        var tail = new byte[(int)Math.Min(1024, stream.Length)]; stream.Position = stream.Length - tail.Length;
        await stream.ReadExactlyAsync(tail, token);
        return Encoding.ASCII.GetString(tail).TrimEnd(' ', '\r', '\n', '\t', '\0', '\f').EndsWith("%%EOF", StringComparison.Ordinal);
    }
    private static async Task<bool> Jpeg(Stream stream, CancellationToken token)
    {
        if (stream.Length < 5) return false;
        var bytes = new byte[3]; await stream.ReadExactlyAsync(bytes, token);
        if (bytes[0] != 255 || bytes[1] != 216 || bytes[2] != 255) return false;
        stream.Position = stream.Length - 2; await stream.ReadExactlyAsync(bytes.AsMemory(0, 2), token);
        return bytes[0] == 255 && bytes[1] == 217;
    }
    private static async Task<bool> Png(Stream stream, CancellationToken token)
    {
        if (stream.Length < 45) return false;
        var signature = new byte[8]; await stream.ReadExactlyAsync(signature, token);
        if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
        var chunk = new byte[8]; var first = true; var dataSeen = false;
        while (stream.Position < stream.Length)
        {
            await stream.ReadExactlyAsync(chunk, token);
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            if (length > stream.Length - stream.Position - 4) return false;
            var type = Encoding.ASCII.GetString(chunk, 4, 4);
            if (first && (type != "IHDR" || length != 13) || !first && type == "IHDR") return false;
            first = false;
            if (type == "IDAT") dataSeen = true;
            stream.Position += length + 4; // Chunk data and CRC are bounded by the staged file.
            if (type == "IEND") return length == 0 && dataSeen && stream.Position == stream.Length;
        }
        return false;
    }
    private static bool Docx(Stream stream, CancellationToken token)
    {
        // Check classic ZIP entry count before materializing the bounded directory.
        var tail = new byte[(int)Math.Min(65557, stream.Length)]; stream.Position = stream.Length - tail.Length; stream.ReadExactly(tail);
        var eocd = -1;
        for (var i = tail.Length - 22; i >= 0; i--) if (tail[i] == 80 && tail[i + 1] == 75 && tail[i + 2] == 5 && tail[i + 3] == 6) { eocd = i; break; }
        if (eocd < 0 || BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10, 2)) > 2048) return false;
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 2048 || zip.Entries.Select(e => e.FullName).Distinct(StringComparer.Ordinal).Count() != zip.Entries.Count) return false;
        if (zip.Entries.Any(e => e.FullName.StartsWith('/') || e.FullName.Contains('\\') || e.FullName.Split('/').Contains(".."))) return false;
        const string contentNs = "http://schemas.openxmlformats.org/package/2006/content-types";
        const string relNs = "http://schemas.openxmlformats.org/package/2006/relationships";
        const string wordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        return Xml(zip, "[Content_Types].xml", "Types", contentNs, reader => reader.LocalName == "Override" && reader.NamespaceURI == contentNs
                && reader.GetAttribute("PartName") == "/word/document.xml" && reader.GetAttribute("ContentType") == "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml", token)
            && Xml(zip, "_rels/.rels", "Relationships", relNs, reader => reader.LocalName == "Relationship" && reader.NamespaceURI == relNs
                && reader.GetAttribute("Type") is "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" or "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument"
                && reader.GetAttribute("Target") is "word/document.xml" or "/word/document.xml" && reader.GetAttribute("TargetMode") != "External", token)
            && (Xml(zip, "word/document.xml", "document", wordNs, reader => reader.LocalName == "body" && reader.NamespaceURI == wordNs, token)
                || Xml(zip, "word/document.xml", "document", "http://purl.oclc.org/ooxml/wordprocessingml/main", reader => reader.LocalName == "body" && reader.NamespaceURI == "http://purl.oclc.org/ooxml/wordprocessingml/main", token));
    }
    private static bool Xml(ZipArchive zip, string name, string root, string ns, Func<XmlReader, bool> requiredElement, CancellationToken token)
    {
        var entry = zip.GetEntry(name);
        if (entry is null || entry.Length <= 0 || entry.Length > DocumentStorage.MaximumBytes) return false;
        using var bytes = entry.Open();
        using var bounded = new LimitedXmlStream(bytes, DocumentStorage.MaximumBytes);
        using var reader = XmlReader.Create(bounded, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = DocumentStorage.MaximumBytes, IgnoreComments = true, IgnoreWhitespace = true });
        reader.MoveToContent();
        if (reader.LocalName != root || reader.NamespaceURI != ns) return false;
        var found = false;
        while (reader.Read()) { token.ThrowIfCancellationRequested(); if (reader.NodeType == XmlNodeType.Element && requiredElement(reader)) found = true; }
        return found;
    }
    private sealed class LimitedXmlStream(Stream inner, long limit) : Stream
    {
        private long _read;
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, (int)Math.Min(count, limit - _read + 1)); _read += n; if (_read > limit) throw new InvalidDataException(); return n; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
