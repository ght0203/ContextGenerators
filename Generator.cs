using System.Text;
using System.Text.Json;

static class Generator
{
    static string Section(SourceFile f) =>
        $"## File: {f.Path}\n\n~~~~{Path.GetExtension(f.Path).TrimStart('.')}\n{f.Text.TrimEnd()}\n~~~~\n\n";

    public static void Export(List<SourceFile> files, string output)
    {
        var modules = Path.Combine(output, "modules");
        if (Directory.Exists(modules)) Directory.Delete(modules, true); // drops stale files
        Directory.CreateDirectory(modules);

        var manifestPath = Path.Combine(output, "MANIFEST.json");
        var old = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifestPath))!
            : new();
        var current = files.ToDictionary(f => f.Path, f => f.Hash);

        var index = new StringBuilder($"# Project index\nGenerated: {DateTime.Now:yyyy-MM-dd HH:mm}\n\n");
        foreach (var group in files.GroupBy(f => f.Module).OrderBy(g => g.Key))
        {
            var body = new StringBuilder($"# Module: {group.Key}\n\n");
            index.AppendLine($"## {group.Key} (modules/{group.Key}.md)");
            foreach (var f in group.OrderBy(f => f.Path))
            {
                body.Append(Section(f));
                index.AppendLine($"- {f.Path}");
            }
            File.WriteAllText(Path.Combine(modules, group.Key + ".md"), body.ToString());
        }
        File.WriteAllText(Path.Combine(output, "00_PROJECT_INDEX.md"), index.ToString());
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine($"Files: {files.Count}");
        Console.WriteLine($"New or changed: {current.Count(c => old.GetValueOrDefault(c.Key) != c.Value)}");
        Console.WriteLine($"Removed: {old.Keys.Count(k => !current.ContainsKey(k))}");
    }

    // Builds one small file holding only what a task needs.
    public static void Bundle(List<SourceFile> files, string output, string[] terms, int maxChars = 60_000)
    {
        terms = terms.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // A term with a file extension (VQDController.cs) or a path pins that file.
        bool Pinned(SourceFile f) =>
        f.Module == "_db" ||
        terms.Any(t => t.Contains('.') &&
            ("/" + f.Path).EndsWith("/" + t.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));

        static int CountOccurrences(string text, string term, int cap = 10)
        {
            if (string.IsNullOrEmpty(term)) return 0;
            int count = 0, idx = 0;
            while (count < cap && (idx = text.IndexOf(term, idx, StringComparison.OrdinalIgnoreCase)) != -1)
            {
                count++;
                idx += term.Length;
            }
            return count;
        }

        int Score(SourceFile f)
        {
            var stem = Path.GetFileNameWithoutExtension(f.Path);
            return terms.Sum(t =>
                (stem.Equals(t, StringComparison.OrdinalIgnoreCase) ? 35 : 0) +
                (f.Path.Contains(t, StringComparison.OrdinalIgnoreCase) ? 20 : 0) +
                CountOccurrences(f.Text, t, 10));
        }

        var bundle = new StringBuilder($"# Task context\nSearch terms: {string.Join(", ", terms)}\n\n");
        var hits = files.Select(f => (File: f, Pin: Pinned(f), Score: Score(f)))
            .Where(x => x.Pin || x.Score > 0)
            .OrderByDescending(x => x.Pin).ThenByDescending(x => x.Score);

        foreach (var hit in hits)
        {
            var section = Section(hit.File);
            if (!hit.Pin && bundle.Length + section.Length > maxChars)
            {
                Console.WriteLine($"Left out (size): {hit.File.Path} ({section.Length:N0} chars)");
                continue;
            }
            bundle.Append(section);
            Console.WriteLine($"Included: {hit.File.Path} ({section.Length:N0} chars{(hit.Pin ? ", pinned" : $", score {hit.Score}")})");
        }
        Console.WriteLine($"Bundle size: {bundle.Length:N0} of {maxChars:N0} chars");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "TASK_CONTEXT.md"), bundle.ToString());
    }
}