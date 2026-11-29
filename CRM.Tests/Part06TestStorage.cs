namespace CRM.Tests;

internal static class Part06TestStorage
{
    private static readonly string BasePath = Path.GetFullPath("C:/J_Test/CRM_portfolio/CRM/artifacts/part06-backend-tests/storage");
    public static string NewRoot() => Path.Combine(BasePath, Guid.NewGuid().ToString("N"));
    public static void Cleanup(string root)
    {
        var absolute = Path.GetFullPath(root);
        if (!absolute.StartsWith(BasePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(Path.GetFileName(absolute), "N", out _))
            throw new InvalidOperationException("Refusing cleanup outside a test-owned storage directory.");
        if (Directory.Exists(absolute)) Directory.Delete(absolute, recursive: true);
    }
}
