using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using Oracle.ManagedDataAccess.Client;

enum DbArgKind { Proc, Table, View }

record DbRequest(DbArgKind Kind, string Spec);

static class DbResolver
{
    public static string ORA_CONN = "Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=10.10.1.41)(PORT=1521))(CONNECT_DATA=(SID=mcsvdb)));User Id=TRACKED_DRCI;Password=QY56DGA042;";
    public static string DB_NAME = "TRACKED_DRCI";

    const string UniversalDispatcherPkg = "MCSV_UNIVERSAL";

    public static (List<SourceFile> VirtualFiles, List<string> ExtraSearchTerms) Resolve(IEnumerable<DbRequest> requests)
    {
        var list = requests
            .Select(r => r with { Spec = r.Spec.Trim() })
            .Where(r => !string.IsNullOrEmpty(r.Spec))
            .DistinctBy(r => $"{r.Kind}:{r.Spec.ToUpperInvariant()}")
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

        foreach (var req in list)
        {
            switch (req.Kind)
            {
                case DbArgKind.Proc:
                    ResolveProc(conn, req.Spec, results, discoveredTerms);
                    break;
                case DbArgKind.Table:
                    ResolveTable(conn, req.Spec, results, discoveredTerms);
                    break;
                case DbArgKind.View:
                    ResolveView(conn, req.Spec, results, discoveredTerms);
                    break;
            }
        }

        return (results, discoveredTerms);
    }

    // =========================================================================
    // 1. TABLE:<[SCHEMA.]TABLE_NAME>
    // =========================================================================
    static void ResolveTable(OracleConnection conn, string spec, List<SourceFile> results, List<string> terms)
    {
        var (owner, tableName) = ParseTwoPartAndResolveSynonym(conn, spec);
        terms.Add(tableName);

        // Fetch columns + comments
        const string colSql = @"
            SELECT c.COLUMN_NAME, c.DATA_TYPE, c.DATA_LENGTH, c.CHAR_LENGTH, c.CHAR_USED,
                   c.DATA_PRECISION, c.DATA_SCALE, c.NULLABLE, c.DATA_DEFAULT, cm.COMMENTS
            FROM ALL_TAB_COLUMNS c
            LEFT JOIN ALL_COL_COMMENTS cm
              ON cm.OWNER = c.OWNER AND cm.TABLE_NAME = c.TABLE_NAME AND cm.COLUMN_NAME = c.COLUMN_NAME
            WHERE c.OWNER = :owner AND c.TABLE_NAME = :tname
            ORDER BY c.COLUMN_ID";

        var colLines = new List<string>();
        var colComments = new List<(string Col, string Comment)>();

        using (var cmd = new OracleCommand(colSql, conn) { BindByName = true, InitialLONGFetchSize = 4000 })
        {
            cmd.Parameters.Add("owner", owner);
            cmd.Parameters.Add("tname", tableName);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var colName = r.GetString(0);
                var formattedType = FormatOracleType(
                    r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetInt32(2),
                    r.IsDBNull(3) ? null : r.GetInt32(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetInt32(5),
                    r.IsDBNull(6) ? null : r.GetInt32(6));

                var nullable = r.GetString(7) == "N" ? " NOT NULL" : "";
                var defVal = r.IsDBNull(8) ? "" : $" DEFAULT {r.GetString(8).Trim()}";
                colLines.Add($"    {colName,-30} {formattedType}{defVal}{nullable}");

                if (!r.IsDBNull(9) && !string.IsNullOrWhiteSpace(r.GetString(9)))
                    colComments.Add((colName, r.GetString(9).Trim()));
            }
        }

        if (colLines.Count == 0)
        {
            Console.WriteLine($"Warning: TABLE:{spec} ({owner}.{tableName}) not found in ALL_TAB_COLUMNS.");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"-- Retrieved from Oracle ({owner}) via TABLE:{spec}");
        var tabComment = QueryTableComment(conn, owner, tableName);
        if (!string.IsNullOrEmpty(tabComment))
            sb.AppendLine($"-- Description: {tabComment}");
        sb.AppendLine();

        // Constraints (PK, UK, FK)
        var constraints = FetchTableConstraints(conn, owner, tableName);
        var allBodyItems = new List<string>(colLines);
        allBodyItems.AddRange(constraints);

        sb.AppendLine($"CREATE TABLE {owner}.{tableName} (");
        sb.AppendLine(string.Join(",\n", allBodyItems));
        sb.AppendLine(");");

        // Column comments
        if (colComments.Count > 0)
        {
            sb.AppendLine("\n-- Column Comments:");
            foreach (var (col, comment) in colComments)
                sb.AppendLine($"--   {col}: {comment.Replace("\n", " ")}");
        }

        // Indexes
        var indexes = FetchTableIndexes(conn, owner, tableName);
        if (indexes.Count > 0)
        {
            sb.AppendLine("\n-- Indexes:");
            foreach (var idx in indexes)
                sb.AppendLine(idx);
        }

        // Active Triggers on this table (important in legacy Oracle apps for sequences/audit/side-effects)
        var triggers = FetchTableTriggers(conn, owner, tableName);
        if (triggers.Count > 0)
        {
            sb.AppendLine("\n-- Table Triggers:");
            foreach (var trg in triggers)
                sb.AppendLine($"--   {trg}");
        }

        var safeText = Scanner.Redact(sb.ToString());
        var virtualPath = $"_db/tables/{owner}_{tableName}.sql";
        results.Add(new SourceFile(virtualPath, "_db", safeText, "ORACLE_LIVE"));
        Console.WriteLine($"Resolved TABLE:{spec} -> {owner}.{tableName} ({colLines.Count} cols, {safeText.Length:N0} chars)");
    }

    static List<string> FetchTableConstraints(OracleConnection conn, string owner, string tableName)
    {
        const string sql = @"
            SELECT c.CONSTRAINT_NAME, c.CONSTRAINT_TYPE,
                   LISTAGG(cc.COLUMN_NAME, ', ') WITHIN GROUP (ORDER BY cc.POSITION) AS COLS,
                   rc.OWNER AS R_OWNER, rc.TABLE_NAME AS R_TABLE,
                   (SELECT LISTAGG(rcc.COLUMN_NAME, ', ') WITHIN GROUP (ORDER BY rcc.POSITION)
                    FROM ALL_CONS_COLUMNS rcc
                    WHERE rcc.OWNER = c.R_OWNER AND rcc.CONSTRAINT_NAME = c.R_CONSTRAINT_NAME) AS R_COLS,
                   c.DELETE_RULE
            FROM ALL_CONSTRAINTS c
            JOIN ALL_CONS_COLUMNS cc
              ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
            LEFT JOIN ALL_CONSTRAINTS rc
              ON rc.OWNER = c.R_OWNER AND rc.CONSTRAINT_NAME = c.R_CONSTRAINT_NAME
            WHERE c.OWNER = :owner
              AND c.TABLE_NAME = :tname
              AND c.CONSTRAINT_TYPE IN ('P', 'U', 'R')
              AND c.STATUS = 'ENABLED'
            GROUP BY c.CONSTRAINT_NAME, c.CONSTRAINT_TYPE, rc.OWNER, rc.TABLE_NAME, c.R_OWNER, c.R_CONSTRAINT_NAME, c.DELETE_RULE
            ORDER BY CASE c.CONSTRAINT_TYPE WHEN 'P' THEN 1 WHEN 'U' THEN 2 ELSE 3 END, c.CONSTRAINT_NAME";

        var list = new List<string>();
        using var cmd = new OracleCommand(sql, conn) { BindByName = true };
        cmd.Parameters.Add("owner", owner);
        cmd.Parameters.Add("tname", tableName);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var name = r.GetString(0);
            var type = r.GetString(1);
            var cols = r.GetString(2);

            if (type == "P")
                list.Add($"    CONSTRAINT {name} PRIMARY KEY ({cols})");
            else if (type == "U")
                list.Add($"    CONSTRAINT {name} UNIQUE ({cols})");
            else if (type == "R" && !r.IsDBNull(4))
            {
                var rOwner = r.GetString(3);
                var rTable = r.GetString(4);
                var rCols = r.IsDBNull(5) ? "" : $"({r.GetString(5)})";
                var delRule = !r.IsDBNull(6) && r.GetString(6) != "NO ACTION" ? $" ON DELETE {r.GetString(6)}" : "";
                list.Add($"    CONSTRAINT {name} FOREIGN KEY ({cols}) REFERENCES {rOwner}.{rTable}{rCols}{delRule}");
            }
        }
        return list;
    }

    static List<string> FetchTableIndexes(OracleConnection conn, string owner, string tableName)
    {
        const string sql = @"
            SELECT i.INDEX_NAME, i.UNIQUENESS,
                   LISTAGG(ic.COLUMN_NAME || CASE WHEN ic.DESCEND = 'DESC' THEN ' DESC' ELSE '' END, ', ')
                       WITHIN GROUP (ORDER BY ic.COLUMN_POSITION) AS COLS
            FROM ALL_INDEXES i
            JOIN ALL_IND_COLUMNS ic
              ON ic.INDEX_OWNER = i.OWNER AND ic.INDEX_NAME = i.INDEX_NAME
            WHERE i.TABLE_OWNER = :owner
              AND i.TABLE_NAME = :tname
              AND NOT EXISTS (
                  SELECT 1 FROM ALL_CONSTRAINTS c
                  WHERE c.OWNER = i.TABLE_OWNER AND c.INDEX_NAME = i.INDEX_NAME AND c.CONSTRAINT_TYPE IN ('P', 'U')
              )
            GROUP BY i.INDEX_NAME, i.UNIQUENESS
            ORDER BY i.INDEX_NAME";

        var list = new List<string>();
        using var cmd = new OracleCommand(sql, conn) { BindByName = true };
        cmd.Parameters.Add("owner", owner);
        cmd.Parameters.Add("tname", tableName);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var uniq = r.GetString(1) == "UNIQUE" ? "UNIQUE " : "";
            list.Add($"CREATE {uniq}INDEX {r.GetString(0)} ON {owner}.{tableName} ({r.GetString(2)});");
        }
        return list;
    }

    static List<string> FetchTableTriggers(OracleConnection conn, string owner, string tableName)
    {
        const string sql = @"
            SELECT OWNER, TRIGGER_NAME, TRIGGER_TYPE, TRIGGERING_EVENT, STATUS
            FROM ALL_TRIGGERS
            WHERE TABLE_OWNER = :owner AND TABLE_NAME = :tname
            ORDER BY TRIGGER_NAME";

        var list = new List<string>();
        using var cmd = new OracleCommand(sql, conn) { BindByName = true };
        cmd.Parameters.Add("owner", owner);
        cmd.Parameters.Add("tname", tableName);

        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add($"{r.GetString(0)}.{r.GetString(1)} ({r.GetString(2)} {r.GetString(3)}) [{r.GetString(4)}] -> tip: pass PROC:{r.GetString(1)} for body");
        return list;
    }

    static string? QueryTableComment(OracleConnection conn, string owner, string objectName)
    {
        const string sql = "SELECT COMMENTS FROM ALL_TAB_COMMENTS WHERE OWNER = :owner AND TABLE_NAME = :tname";
        using var cmd = new OracleCommand(sql, conn) { BindByName = true };
        cmd.Parameters.Add("owner", owner);
        cmd.Parameters.Add("tname", objectName);
        var val = cmd.ExecuteScalar() as string;
        return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
    }

    // =========================================================================
    // 2. VIEW:<[SCHEMA.]VIEW_NAME> (supports standard Views & Materialized Views)
    // =========================================================================
    static void ResolveView(OracleConnection conn, string spec, List<SourceFile> results, List<string> terms)
    {
        var (owner, viewName) = ParseTwoPartAndResolveSynonym(conn, spec);
        terms.Add(viewName);

        // ALL_VIEWS.TEXT is a LONG column in Oracle; setting InitialLONGFetchSize = -1 fetches the full text!
        string? viewQuery = null;
        string viewKind = "VIEW";

        const string viewSql = "SELECT TEXT FROM ALL_VIEWS WHERE OWNER = :owner AND VIEW_NAME = :vname";
        using (var cmd = new OracleCommand(viewSql, conn) { BindByName = true, InitialLONGFetchSize = -1 })
        {
            cmd.Parameters.Add("owner", owner);
            cmd.Parameters.Add("vname", viewName);
            using var r = cmd.ExecuteReader();
            if (r.Read() && !r.IsDBNull(0))
                viewQuery = r.GetString(0);
        }

        // Fallback: check ALL_MVIEWS in case it is a Materialized View
        if (viewQuery == null)
        {
            const string mviewSql = "SELECT QUERY FROM ALL_MVIEWS WHERE OWNER = :owner AND MVIEW_NAME = :vname";
            using var cmd = new OracleCommand(mviewSql, conn) { BindByName = true, InitialLONGFetchSize = -1 };
            cmd.Parameters.Add("owner", owner);
            cmd.Parameters.Add("vname", viewName);
            using var r = cmd.ExecuteReader();
            if (r.Read() && !r.IsDBNull(0))
            {
                viewQuery = r.GetString(0);
                viewKind = "MATERIALIZED VIEW";
            }
        }

        if (viewQuery == null)
        {
            Console.WriteLine($"Warning: VIEW:{spec} ({owner}.{viewName}) not found in ALL_VIEWS or ALL_MVIEWS.");
            return;
        }

        // Fetch resolved column output signature so the LLM knows exact types returned by the view
        const string colSql = @"
            SELECT COLUMN_NAME, DATA_TYPE, DATA_LENGTH, CHAR_LENGTH, CHAR_USED, DATA_PRECISION, DATA_SCALE, NULLABLE
            FROM ALL_TAB_COLUMNS
            WHERE OWNER = :owner AND TABLE_NAME = :vname
            ORDER BY COLUMN_ID";

        var cols = new List<string>();
        using (var cmd = new OracleCommand(colSql, conn) { BindByName = true })
        {
            cmd.Parameters.Add("owner", owner);
            cmd.Parameters.Add("vname", viewName);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var typeStr = FormatOracleType(
                    r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetInt32(2),
                    r.IsDBNull(3) ? null : r.GetInt32(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetInt32(5),
                    r.IsDBNull(6) ? null : r.GetInt32(6));
                var nullStr = r.GetString(7) == "N" ? " NOT NULL" : "";
                cols.Add($"--   {r.GetString(0),-30} {typeStr}{nullStr}");
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"-- Retrieved from Oracle ({owner}) via VIEW:{spec}");
        var comment = QueryTableComment(conn, owner, viewName);
        if (!string.IsNullOrEmpty(comment))
            sb.AppendLine($"-- Description: {comment}");

        if (cols.Count > 0)
        {
            sb.AppendLine("-- Columns:");
            foreach (var c in cols) sb.AppendLine(c);
        }
        sb.AppendLine();
        sb.AppendLine($"CREATE OR REPLACE {viewKind} {owner}.{viewName} AS");
        sb.AppendLine(viewQuery.TrimEnd());
        sb.AppendLine(";");

        var safeText = Scanner.Redact(sb.ToString());
        var virtualPath = $"_db/views/{owner}_{viewName}.sql";
        results.Add(new SourceFile(virtualPath, "_db", safeText, "ORACLE_LIVE"));
        Console.WriteLine($"Resolved VIEW:{spec} -> {owner}.{viewName} ({cols.Count} cols, {safeText.Length:N0} chars)");
    }

    static (string Owner, string ObjectName) ParseTwoPartAndResolveSynonym(OracleConnection conn, string spec)
    {
        var parts = spec.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var owner = (parts.Length >= 2 ? parts[0] : DB_NAME).ToUpperInvariant();
        var name = parts[^1].ToUpperInvariant();

        // Check if (owner, name) or (PUBLIC, name) is a synonym pointing to another schema/object
        const string synSql = @"
            SELECT TABLE_OWNER, TABLE_NAME
            FROM ALL_SYNONYMS
            WHERE SYNONYM_NAME = :name
              AND OWNER IN (:owner, 'PUBLIC')
              AND DB_LINK IS NULL
            ORDER BY CASE WHEN OWNER = :owner THEN 1 ELSE 2 END
            FETCH FIRST 1 ROWS ONLY";

        using var cmd = new OracleCommand(synSql, conn) { BindByName = true };
        cmd.Parameters.Add("name", name);
        cmd.Parameters.Add("owner", owner);

        using var r = cmd.ExecuteReader();
        if (r.Read() && !r.IsDBNull(0) && !r.IsDBNull(1))
            return (r.GetString(0), r.GetString(1));

        return (owner, name);
    }

    static string FormatOracleType(string dataType, int? dataLen, int? charLen, string? charUsed, int? precision, int? scale)
    {
        if (dataType is "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR")
        {
            var len = charLen ?? dataLen ?? 0;
            var unit = charUsed == "C" && dataType is "VARCHAR2" or "CHAR" ? " CHAR" : "";
            return $"{dataType}({len}{unit})";
        }
        if (dataType == "NUMBER")
        {
            if (precision.HasValue && scale.HasValue && scale.Value != 0) return $"NUMBER({precision},{scale})";
            if (precision.HasValue) return $"NUMBER({precision})";
            return "NUMBER";
        }
        if (dataType == "RAW" && dataLen.HasValue) return $"RAW({dataLen})";
        return dataType; // DATE, TIMESTAMP(6), CLOB, BLOB, etc.
    }

    // =========================================================================
    // 3. PROC:<[SCHEMA.][PACKAGE.]SUBPROGRAM>
    // =========================================================================
    static void ResolveProc(OracleConnection conn, string spec, List<SourceFile> results, List<string> discoveredTerms)
    {
        var matches = ResolveProcTargets(conn, spec);
        if (matches.Count == 0)
        {
            Console.WriteLine($"Warning: PROC:{spec} not found as standalone object or packaged procedure in {DB_NAME}.");
            return;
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
                var full = FetchObjectLines(conn, owner, objectName);
                if (full.SpecLines.Count > 0)
                    sb.AppendLine("CREATE OR REPLACE " + string.Concat(full.SpecLines)).AppendLine("/");
                if (full.BodyLines.Count > 0)
                    sb.AppendLine("CREATE OR REPLACE " + string.Concat(full.BodyLines)).AppendLine("/");
            }
            else
            {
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

                if (!objectName.Equals(UniversalDispatcherPkg, StringComparison.OrdinalIgnoreCase))
                {
                    var dispatchSnippet = FindUniversalDispatcherCall(conn, owner, objectName, subProgram, out var actionCode);
                    if (dispatchSnippet != null)
                    {
                        sb.AppendLine($"-- [{UniversalDispatcherPkg} DISPATCHER CALL / WMS_DEF MAPPING]");
                        sb.AppendLine(dispatchSnippet.TrimEnd()).AppendLine();
                        if (!string.IsNullOrEmpty(actionCode))
                        {
                            discoveredTerms.Add(actionCode);
                            Console.WriteLine($"  -> Found {UniversalDispatcherPkg} dispatch mapping (action token: {actionCode})");
                        }
                    }
                }
            }

            var safeText = Scanner.Redact(sb.ToString());
            var virtualPath = $"_db/procs/{label.Replace('.', '_')}.sql";
            results.Add(new SourceFile(virtualPath, "_db", safeText, "ORACLE_LIVE"));
            Console.WriteLine($"Resolved PROC:{spec} -> {owner}.{label} ({safeText.Length:N0} chars)");
        }
    }

    static List<(string Owner, string ObjectName, string? SubProgram)> ResolveProcTargets(OracleConnection conn, string spec)
    {
        var parts = spec.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var targets = new List<(string, string, string?)>();

        if (parts.Length == 1)
        {
            var name = parts[0];
            if (CodeObjectExists(conn, DB_NAME, name))
            {
                targets.Add((DB_NAME, name.ToUpperInvariant(), null));
                return targets;
            }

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
            if (CodeObjectExists(conn, DB_NAME, parts[0]))
            {
                targets.Add((DB_NAME, parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant()));
                return targets;
            }
            if (CodeObjectExists(conn, parts[0], parts[1]))
            {
                targets.Add((parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), null));
                return targets;
            }
        }

        if (parts.Length >= 3)
            targets.Add((parts[0].ToUpperInvariant(), parts[1].ToUpperInvariant(), parts[2].ToUpperInvariant()));

        return targets;
    }

    static bool CodeObjectExists(OracleConnection conn, string owner, string objectName)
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
            WHERE OWNER = UPPER(:owner) AND NAME = UPPER(:name)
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
            else body.Add(text);
        }
        return (spec, body);
    }

    static string? ExtractSpecDeclaration(List<string> specLines, string subProgram)
    {
        if (specLines.Count == 0) return null;
        var m = Regex.Match(
            string.Concat(specLines),
            $@"^[ \t]*(PROCEDURE|FUNCTION)\s+""?{Regex.Escape(subProgram)}""?\b[\s\S]*?;",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return m.Success ? m.Value : null;
    }

    static string? ExtractBodySubprogram(List<string> bodyLines, string subProgram)
    {
        if (bodyLines.Count == 0) return null;

        var headerRegex = new Regex($@"^\s*(PROCEDURE|FUNCTION)\s+""?{Regex.Escape(subProgram)}""?\b", RegexOptions.IgnoreCase);
        var anySubprogHeader = new Regex(@"^\s*(PROCEDURE|FUNCTION)\s+""?\w+""?\s*(\(|RETURN\b|IS\b|AS\b)", RegexOptions.IgnoreCase);
        var explicitEndRegex = new Regex($@"\bEND\s+""?{Regex.Escape(subProgram)}""?\s*;", RegexOptions.IgnoreCase);

        var extractedBlocks = new List<string>();

        for (int i = 0; i < bodyLines.Count; i++)
        {
            if (!headerRegex.IsMatch(bodyLines[i])) continue;
            if (IsForwardDeclaration(bodyLines, i, out int declEndLine))
            {
                i = declEndLine;
                continue;
            }

            var sb = new StringBuilder();
            int beginDepth = 0;
            bool seenIsAs = false;

            for (int j = i; j < bodyLines.Count; j++)
            {
                var line = bodyLines[j];
                var clean = StripLineCommentAndStrings(line);

                if (j > i && seenIsAs && beginDepth <= 0 && sb.Length > 0 && anySubprogHeader.IsMatch(clean))
                {
                    i = j - 1;
                    break;
                }

                sb.Append(line);

                if (explicitEndRegex.IsMatch(clean))
                {
                    i = j;
                    break;
                }

                if (!seenIsAs && Regex.IsMatch(clean, @"\b(IS|AS)\b", RegexOptions.IgnoreCase))
                    seenIsAs = true;

                beginDepth += Regex.Matches(clean, @"\bBEGIN\b", RegexOptions.IgnoreCase).Count;
                int blockEnds = Regex.Matches(clean, @"\bEND(?:\s+(?!IF\b|LOOP\b|CASE\b)""?\w+""?)?\s*;", RegexOptions.IgnoreCase).Count;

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
            if (Regex.IsMatch(clean, @"\b(IS|AS)\b", RegexOptions.IgnoreCase)) { endIdx = k; return false; }
            if (clean.Contains(';')) { endIdx = k; return true; }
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
        return idx < 0 ? null : string.Concat(lines.Skip(idx).Take(maxLines));
    }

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
                    var m = Regex.Match(text, @"(?:=|WHEN)\s*'([A-Z0-9_ -]{3,})'", RegexOptions.IgnoreCase);
                    if (m.Success) actionCode = m.Groups[1].Value;
                }

                if (lineNo >= hitLine) passedCallLine = true;
                sb.Append($"{lineNo,6}: {text}");

                if (passedCallLine && lineNo > hitLine && text.Contains(");"))
                    break;
            }
            snippets.Add(sb.ToString());
        }

        return string.Join("\n---\n", snippets);
    }
}