if (args.Length < 2 || !Directory.Exists(args[0]))
{
    Console.WriteLine("Usage: <repoPath> <outputPath> [search terms...] [PROC:<name>] [TABLE:<name>] [VIEW:<name>] [--max=60000]");
    return 1;
}

var files = Scanner.Scan(Path.GetFullPath(args[0]));
var output = Path.GetFullPath(args[1]);

if (args.Length == 2)
{
    Generator.Export(files, output);
}
else
{
    var max = 60_000;
    var terms = new List<string>();
    var dbRequests = new List<DbRequest>();

    foreach (var arg in args[2..])
    {
        if (arg.StartsWith("--max=", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg[6..], out var n))
        {
            max = n;
        }
        else if (TryParseDbArg(arg, out var dbReq))
        {
            dbRequests.Add(dbReq);
            terms.Add(dbReq.Spec);
            if (dbReq.Spec.Contains('.'))
                terms.Add(dbReq.Spec.Split('.')[^1]);
        }
        else
        {
            terms.Add(arg);
        }
    }

    if (dbRequests.Count > 0)
    {
        var (virtualDbFiles, extraTerms) = DbResolver.Resolve(dbRequests);
        files.AddRange(virtualDbFiles);
        terms.AddRange(extraTerms);
    }

    Generator.Bundle(files, output, terms.ToArray(), max);
}
return 0;

static bool TryParseDbArg(string arg, out DbRequest request)
{
    ReadOnlySpan<(string Prefix, DbArgKind Kind)> prefixes =
    [
        ("PROC:",  DbArgKind.Proc),
        ("TABLE:", DbArgKind.Table),
        ("VIEW:",  DbArgKind.View)
    ];

    foreach (var (prefix, kind) in prefixes)
    {
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var spec = arg[prefix.Length..].Trim();
            if (!string.IsNullOrEmpty(spec))
            {
                request = new DbRequest(kind, spec);
                return true;
            }
        }
    }

    request = default!;
    return false;
}