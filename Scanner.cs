using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

record SourceFile(string Path, string Module, string Text, string Hash);

static class Scanner
{
    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".sln", ".slnx", ".csproj", ".cs", ".cshtml", ".js", ".jsx", ".ts", ".tsx", ".css", ".sql", ".md", ".json" };
    // Note: dropped ".config" so packages.config isn't indexed; web.config/app.config were already skipped.

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".svn", ".vs", "bin", "obj", "node_modules", "packages", "dist", "build", "coverage", "claude-context", "Web References", "Service References" };

    // Relative path fragments to skip (vendored assets, Web API HelpPage scaffolding, jQuery UI themes)
    static readonly string[] SkipPathFragments =
    [
        "/wwwroot/lib",
        "/FrontEnd/plugins",
        "/Areas/HelpPage",
        "/Content/themes"
    ];

    // Secrets, minified files, vendor JS/CSS, and .NET auto-generated designer/metadata files
    static readonly Regex SkipFiles = new(
        @"(^\.env|^appsettings.*\.json$|^web(\..+)?\.config$|^app\.config$|^connectionstrings|^secrets" +
        @"|\.min\.(js|css)$|\.d\.ts$|^package-lock\.json$|^bower\.json$" +
        @"|^AssemblyInfo\.cs$|\.designer\.cs$|^Reference\.cs$|^WMS_DataSet\.cs$" +
        @"|^(jquery|modernizr|knockout|bootstrap|respond)([.-]|$)|-vsdoc\.js$|\.intellisense\.js$|^_references\.js$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex Secret = new(
        @"(?<key>(password|passwd|pwd|secret|api[_-]?key|token)\w*[""']?\s*[:=]\s*[$@]*[""'])(?<value>[^""'\r\n]{3,})(?=[""'])" +
        @"|(?<key>\b(password|pwd)=)(?<value>[^;""'\s{}()]{3,})(?=[;""'])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Projects large enough to warrant splitting by 2nd-level folder (e.g., CLIENT_WEB_Controllers.md)
    static readonly HashSet<string> SplitModules = new(StringComparer.OrdinalIgnoreCase)
        { "CLIENT_WEB" };

    public static List<SourceFile> Scan(string root)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var candidateFiles = new List<string>();
        var pending = new Stack<string>([root]);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
            {
                var dirName = Path.GetFileName(sub);
                var normSub = sub.Replace('\\', '/');
                if (SkipDirs.Contains(dirName)) continue;
                if (SkipPathFragments.Any(frag => normSub.EndsWith(frag, StringComparison.OrdinalIgnoreCase))) continue;
                pending.Push(sub);
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                var name = Path.GetFileName(file);
                if (!Extensions.Contains(Path.GetExtension(file)) || SkipFiles.IsMatch(name)) continue;
                if (new FileInfo(file).Length > 500_000)
                {
                    Console.WriteLine($"Skipped (too large): {file}");
                    continue;
                }
                candidateFiles.Add(file);
            }
        }

        var results = new ConcurrentBag<SourceFile>();
        Parallel.ForEach(candidateFiles, file =>
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var module = ResolveModule(relative);
            var text = Secret.Replace(File.ReadAllText(file), "${key}***REDACTED***");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            results.Add(new SourceFile(relative, module, text, hash));
        });

        return results.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static string ResolveModule(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length == 1) return "_root";
        if (SplitModules.Contains(parts[0]) && parts.Length > 2)
            return $"{parts[0]}_{parts[1]}"; // e.g., CLIENT_WEB_Controllers, CLIENT_WEB_Scripts
        return parts[0];
    }

    public static string Redact(string input) =>
        Secret.Replace(input, "${key}***REDACTED***");
}