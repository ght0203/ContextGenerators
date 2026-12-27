using System.Text;
using System.Text.RegularExpressions;
using Oracle.ManagedDataAccess.Client;

static class ProcResolver
{
    public static string ORA_CONN = "Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=10.10.1.41)(PORT=1521))(CONNECT_DATA=(SID=mcsvdb)));User Id=TRACKED_DRCI;Password=QY56DGA042;";
    public static string DB_NAME = "TRACKED_DRCI";

    // Universal router package that maps WMS_DEF* inputs to target package procedures
    const string UniversalDispatcherPkg = "MCSV_UNIVERSAL";

    public static (List<SourceFile> VirtualFiles, List<string> ExtraSearchTerms) Resolve(IEnumerable<string> procArgs)
    {
        var list = procArgs
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var results = new List<SourceFile>();
        var discoveredTerms = new List<string>();
        if (list.Count == 0) return (results, discoveredTerms);

        using var conn = new OracleConnection(ORA_CONN);
        try
        {
            conn.Open();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error connecting to Oracle ({DB_NAME}): {ex.Message}");
            return (results, discoveredTerms);
        }

        foreach (var spec in list)
        {
            var matches = ResolveTargets(conn, spec);
            if (matches.Count == 0)
            {
                Console.WriteLine($"Warning: PROC:{spec} not found as standalone object or packaged procedure in {DB_NAME}.");
                continue;
            }

            foreach (var (owner, objectName, subProgram) in matches)
            {
                var label = subProgram != null ? $"{objectName}.{subProgram}" : objectName;
                discoveredTerms.Add(objectName);
                if (subProgram != null) discoveredTerms.Add(subProgram);

                var sb = new StringBuilder();
                sb.AppendLine($"-- Retrieved from Oracle ({owner}) via PROC:{spec}");
                sb.AppendLine($"-- Target: {owner}.{label}");
                sb.AppendLine();

                if (subProgram == null)
                {
                    // Standalone PROCEDURE/FUNCTION or whole PACKAGE
                    var full = FetchObjectLines(conn, owner, objectName);
                    if (full.SpecLines.Count > 0)
                        sb.AppendLine("CREATE OR REPLACE " + string.Concat(full.SpecLines)).AppendLine("/");
                    if (full.BodyLines.Count > 0)
                        sb.AppendLine("CREATE OR REPLACE " + string.Concat(full.BodyLines)).AppendLine("/");
                }
                else
                {
                    // Packaged subprogram: extract Spec declaration + Body implementation
                    var pkg = FetchObjectLines(conn, owner, objectName);
                    var specDecl = ExtractSpecDeclaration(pkg.SpecLines, subProgram);
                    var bodyImpl = ExtractBodySubprogram(pkg.BodyLines, subProgram);

                    if (specDecl != null)
                    {
                        sb.AppendLine($"-- [{objectName} PACKAGE SPEC DECLARATION]");
                        sb.AppendLine(specDecl.TrimEnd()).AppendLine();
                    }

                    if (bodyImpl != null)
                    {
                        sb.AppendLine($"-- [{objectName} PACKAGE BODY IMPLEMENTATION]");
                        sb.AppendLine(bodyImpl.TrimEnd()).AppendLine();
                    }
                    else
                    {
                        sb.AppendLine($"-- Warning: Could not slice {subProgram} cleanly from {objectName} body; falling back to line window.");
                        var fallback = ExtractLineWindow(pkg.BodyLines, subProgram, 200);
                        if (fallback != null) sb.AppendLine(fallback);
                    }

                    // Also check if MCSV_UNIVERSAL dispatches to this procedure (extracts WMS_DEF* mapping + action code!)
                    if (!objectName.Equals(UniversalDispatcherPkg, StringComparison.OrdinalIgnoreCase))
                    {
                        var dispatchSnippet = FindUniversalDispatcherCall(conn, owner, objectName, subProgram, out var actionCode);
                        if (dispatchSnippet != null)
                        {
                            sb.AppendLine($"-- [{UniversalDispatcherPkg} DISPATCHER CALL / WMS_DEF MAPPING]");
                            sb.AppendLine(dispatchSnippet.TrimEnd()).AppendLine();
                            if (!string.IsNullOrEmpty(actionCode))
                            {
                                // Add the dispatcher action code to C# search terms so callers passing that code are found!
                                discoveredTerms.Add(actionCode);
                                Console.WriteLine($"  -> Found {UniversalDispatcherPkg} dispatch mapping (action token: {actionCode})");
                            }
                        }
                    }
                }

                var safeText = Scanner.Redact(sb.ToString());
                var virtualPath = $"_procs/{label.Replace('.', '_')}.sql";
                results.Add(new SourceFile(virtualPath, "_procs", safeText, "ORACLE_LIVE"));
                Console.WriteLine($"Resolved PROC:{spec} -> {owner}.{label} ({safeText.Length:N0} chars)");
            }
        }

        return (results, discoveredTerms);
    }

    // Resolves PROC:<arg> into one or more (Owner, ObjectName, SubProgram?) tuples
    static List<(string Owner, string ObjectName, string? SubProgram)> ResolveTargets(OracleConnection conn, string spec)
    {
        var parts = spec.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var targets = new List<(string, string, string?)>();

        if (parts.Length == 1)
        {
            var name = parts[0];

            // 1. Is it a standalone PROCEDURE/FUNCTION/PACKAGE in DB_NAME?
            if (ObjectExists(conn, DB_NAME, name))
            {
                targets.Add((DB_NAME, name.ToUpperInvariant(), null));
                return targets;
            }

            // 2. Otherwise search ALL_PROCEDURES for any package in DB_NAME containing this subprogram!
            const string findPkgSql = @"
                SELECT DISTINCT OWNER, OBJECT_NAME, PROCEDURE_NAME
                FROM ALL_PROCEDURES
                WHERE OWNER = UPPER(:owner)
                  AND UPPER(PROCEDURE_NAME) = UPPER(:procName)
                  AND OBJECT_TYPE = 'PACKAGE'
                ORDER BY OBJECT_NAME";

            using var cmd = new OracleCommand(findPkgSql, conn) { BindByName = true };
            cmd.Parameters.Add("owner", DB_NAME);
            cmd.Parameters.Add("procName", name);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                targets.Add((r.GetString(0), r.GetString(1), r.GetString(2)));

            return targets;
        }

        if (parts.Length == 2)
        {
            // Check DB_NAME.<PACKAGE>.<SUBPROGRAM> first (e.g., MCSV_DEL_MASTERDATA.EDIT_BUSINESS_UNIT_HEAD)
            if (ObjectExists(conn, DB_NAME, parts[0]))
            {
                targets.Add((DB_NAME, parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant()));
                return targets;
            }

            // Otherwise check <SCHEMA>.<STANDALONE_OBJECT>
            if (ObjectExists(conn, parts[0], parts[1]))
            {
                targets.Add((parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), null));
                return targets;
            }
        }

        if (parts.Length >= 3)
        {
            // <SCHEMA>.<PACKAGE>.<SUBPROGRAM> (e.g., TRACKED_DRCI.MCSV_UNIVERSAL.PROCESS_PACKAGE)
            targets.Add((parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), parts[2].ToUpperInvariant()));
        }

        return targets;
    }

    static bool ObjectExists(OracleConnection conn, string owner, string objectName)
    {
        const string sql = @"
            SELECT 1 FROM ALL_OBJECTS
            WHERE OWNER = UPPER(:owner)
              AND OBJECT_NAME = UPPER(:name)
              AND OBJECT_TYPE IN ('PACKAGE', 'PACKAGE BODY', 'PROCEDURE', 'FUNCTION', 'TRIGGER', 'TYPE')
            FETCH FIRST 1 ROWS ONLY";

        using var cmd = new OracleCommand(sql, conn) { BindByName = true };
        cmd.Parameters.Add("owner", owner);
        cmd.Parameters.Add("name", objectName);
        return cmd.ExecuteScalar() != null;
    }

    static (List<string> SpecLines, List<string> BodyLines) FetchObjectLines(OracleConnection conn, string owner, string name)
    {
        const string sql = @"
            SELECT TYPE, LINE, TEXT
            FROM ALL_SOURCE
            WHERE OWNER = UPPER(:owner)
              AND NAME  = UPPER(:name)
            ORDER BY TYPE, LINE";

        var spec = new List<string>();
        var body = new List<string>();

        using var cmd = new OracleCommand(sql, conn) { BindByName = true };
        cmd.Parameters.Add("owner", owner);
        cmd.Parameters.Add("name", name);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var type = r.GetString(0);
            var text = r.IsDBNull(2) ? "\n" : r.GetString(2);
            if (type == "PACKAGE") spec.Add(text);
            else body.Add(text); // PACKAGE BODY, PROCEDURE, FUNCTION
        }

        return (spec, body);
    }

    // Extracts `PROCEDURE foo(...);` from PACKAGE spec
    static string? ExtractSpecDeclaration(List<string> specLines, string subProgram)
    {
        if (specLines.Count == 0) return null;
        var fullSpec = string.Concat(specLines);
        var escaped = Regex.Escape(subProgram);
        var m = Regex.Match(
            fullSpec,
            $@"^[ \t]*(PROCEDURE|FUNCTION)\s+""?{escaped}""?\b[\s\S]*?;",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return m.Success ? m.Value : null;
    }

    // Extracts overloaded or single `PROCEDURE|FUNCTION <subProgram> ... END [<subProgram>];` from PACKAGE BODY.
    // Handles bare `END;` and nested BEGIN..END / IF..END IF / LOOP..END LOOP / CASE..END CASE blocks.
    static string? ExtractBodySubprogram(List<string> bodyLines, string subProgram)
    {
        if (bodyLines.Count == 0) return null;

        var headerRegex = new Regex(
            $@"^\s*(PROCEDURE|FUNCTION)\s+""?{Regex.Escape(subProgram)}""?\b",
            RegexOptions.IgnoreCase);

        // Next top-level procedure/function declaration (safety boundary if nested block counting drifts)
        var anySubprogHeader = new Regex(
            @"^\s*(PROCEDURE|FUNCTION)\s+""?\w+""?\s*(\(|RETURN\b|IS\b|AS\b)",
            RegexOptions.IgnoreCase);

        var extractedBlocks = new List<string>();

        for (int i = 0; i < bodyLines.Count; i++)
        {
            if (!headerRegex.IsMatch(bodyLines[i])) continue;

            // Ignore forward declarations in package body that end with `;` before `IS` or `AS`
            if (IsForwardDeclaration(bodyLines, i, out int declEndLine))
            {
                i = declEndLine;
                continue;
            }

            var sb = new StringBuilder();
            int beginDepth = 0;
            bool seenIsAs = false;
            var explicitEndRegex = new Regex($@"\bEND\s+""?{Regex.Escape(subProgram)}""?\s*;", RegexOptions.IgnoreCase);

            for (int j = i; j < bodyLines.Count; j++)
            {
                var line = bodyLines[j];
                var clean = StripLineCommentAndStrings(line);

                // Safety guard: if we already passed a BEGIN and hit another top-level PROCEDURE/FUNCTION at depth 0
                if (j > i && seenIsAs && beginDepth <= 0 && sb.Length > 0 && anySubprogHeader.IsMatch(clean))
                {
                    i = j - 1;
                    break;
                }

                sb.Append(line);

                // Fast exit if the author explicitly wrote `END EDIT_BUSINESS_UNIT_HEAD;`
                if (explicitEndRegex.IsMatch(clean))
                {
                    i = j;
                    break;
                }

                if (!seenIsAs && Regex.IsMatch(clean, @"\b(IS|AS)\b", RegexOptions.IgnoreCase))
                    seenIsAs = true;

                // Count `BEGIN` and `CASE` blocks vs `END;` (ignoring `END IF;`, `END LOOP;`, `END CASE;` properly)
                // Note: `BEGIN` opens a `BEGIN ... END [name];` block.
                int begins = Regex.Matches(clean, @"\bBEGIN\b", RegexOptions.IgnoreCase).Count;
                beginDepth += begins;

                // Match `END;` or `END <identifier>;` that is NOT `END IF`, `END LOOP`, or `END CASE`
                int blockEnds = Regex.Matches(
                    clean,
                    @"\bEND(?:\s+(?!IF\b|LOOP\b|CASE\b)""?\w+""?)?\s*;",
                    RegexOptions.IgnoreCase).Count;

                if (blockEnds > 0 && beginDepth > 0)
                {
                    beginDepth -= blockEnds;
                    if (seenIsAs && beginDepth <= 0)
                    {
                        i = j;
                        break;
                    }
                }
            }

            extractedBlocks.Add(sb.ToString());
        }

        return extractedBlocks.Count > 0 ? string.Join("\n\n", extractedBlocks) : null;
    }

    static bool IsForwardDeclaration(List<string> lines, int startIdx, out int endIdx)
    {
        for (int k = startIdx; k < Math.Min(lines.Count, startIdx + 40); k++)
        {
            var clean = StripLineCommentAndStrings(lines[k]);
            if (Regex.IsMatch(clean, @"\b(IS|AS)\b", RegexOptions.IgnoreCase))
            {
                endIdx = k;
                return false;
            }
            if (clean.Contains(';'))
            {
                endIdx = k;
                return true;
            }
        }
        endIdx = startIdx;
        return false;
    }

    static string StripLineCommentAndStrings(string line)
    {
        var noStrings = Regex.Replace(line, @"'([^']|'')*'", "''");
        int commentIdx = noStrings.IndexOf("--", StringComparison.Ordinal);
        return commentIdx >= 0 ? noStrings[..commentIdx] : noStrings;
    }

    static string? ExtractLineWindow(List<string> lines, string subProgram, int maxLines)
    {
        int idx = lines.FindIndex(l => l.Contains(subProgram, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return null;
        return string.Concat(lines.Skip(idx).Take(maxLines));
    }

    // Looks inside MCSV_UNIVERSAL for the call site (e.g., MCSV_DEL_MASTERDATA.EDIT_BUSINESS_UNIT_HEAD(I_BU_CODE => WMS_DEF3...))
    // so you immediately see which WMS_DEF1..N fields map to which parameters and which action trigger calls it!
    static string? FindUniversalDispatcherCall(
        OracleConnection conn, string owner, string targetPkg, string targetProc, out string? actionCode)
    {
        actionCode = null;
        const string sql = @"
            SELECT LINE
            FROM ALL_SOURCE
            WHERE OWNER = UPPER(:owner)
              AND NAME  = :univPkg
              AND TYPE  = 'PACKAGE BODY'
              AND UPPER(TEXT) LIKE '%' || UPPER(:procName) || '%'
            FETCH FIRST 3 ROWS ONLY";

        var hitLines = new List<int>();
        using (var cmd = new OracleCommand(sql, conn) { BindByName = true })
        {
            cmd.Parameters.Add("owner", owner);
            cmd.Parameters.Add("univPkg", UniversalDispatcherPkg);
            cmd.Parameters.Add("procName", targetProc);
            using var r = cmd.ExecuteReader();
            while (r.Read()) hitLines.Add(r.GetInt32(0));
        }

        if (hitLines.Count == 0) return null;

        var snippets = new List<string>();
        foreach (var hitLine in hitLines)
        {
            // Fetch ~25 lines before (captures the IF/ELSIF WMS_ACTION = '...' condition)
            // and ~55 lines after (captures all I_PARAM => WMS_DEF* mappings up to `);`)
            const string sliceSql = @"
                SELECT LINE, TEXT
                FROM ALL_SOURCE
                WHERE OWNER = UPPER(:owner)
                  AND NAME  = :univPkg
                  AND TYPE  = 'PACKAGE BODY'
                  AND LINE BETWEEN :startLine AND :endLine
                ORDER BY LINE";

            using var sliceCmd = new OracleCommand(sliceSql, conn) { BindByName = true };
            sliceCmd.Parameters.Add("owner", owner);
            sliceCmd.Parameters.Add("univPkg", UniversalDispatcherPkg);
            sliceCmd.Parameters.Add("startLine", Math.Max(1, hitLine - 25));
            sliceCmd.Parameters.Add("endLine", hitLine + 55);

            var sb = new StringBuilder();
            bool passedCallLine = false;
            using var r = sliceCmd.ExecuteReader();
            while (r.Read())
            {
                int lineNo = r.GetInt32(0);
                string text = r.IsDBNull(1) ? "" : r.GetString(1);

                if (lineNo < hitLine && actionCode == null)
                {
                    // Try capturing the action string literal in `IF ... = 'EDIT_BU_HEAD' THEN` or `WHEN 'EDIT_BU_HEAD' THEN`
                    var m = Regex.Match(text, @"(?:=|WHEN)\s*'([A-Z0-9_ -]{3,})'", RegexOptions.IgnoreCase);
                    if (m.Success) actionCode = m.Groups[1].Value;
                }

                if (lineNo >= hitLine) passedCallLine = true;
                sb.Append($"{lineNo,6}: {text}");

                // Stop cleanly right after the call's closing `);` (plus a couple lines of output assignment)
                if (passedCallLine && lineNo > hitLine && text.Contains(");"))
                    break;
            }
            snippets.Add(sb.ToString());
        }

        return string.Join("\n---\n", snippets);
    }
}