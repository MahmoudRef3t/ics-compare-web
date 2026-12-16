using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using IcsCompare.Web.Core;

namespace IcsCompare.Web.Data;

public sealed class ReadOptions
{
    public int BatchSize { get; set; } = 100;
    public int MaxParallel { get; set; } = 4;
    public int CommandTimeoutSeconds { get; set; } = 60;
    public bool IgnoreFormatting { get; set; } = true;
}

public sealed record ReadProgress(string Side, string Phase, int Read, int Total, int Failed, ObjectKind? Kind, IReadOnlyDictionary<ObjectKind, int> ByKind);

/// <summary>
/// Reads a database schema in three phases: exact counts, then definitions in batches,
/// then the structural facts. Counts on screen are objects completed, never rows returned.
/// </summary>
public sealed class SchemaReader
{
    private readonly ReadOptions _options;

    public SchemaReader(ReadOptions options) => _options = options;

    public async Task<DatabaseSnapshot> ReadAsync(string connectionString, string side,
        IProgress<ReadProgress>? progress, CancellationToken ct)
    {
        await using var conn = await SqlSession.OpenAsync(connectionString, ct);

        var snapshot = new DatabaseSnapshot
        {
            Server = conn.DataSource,
            Database = conn.Database,
            MajorVersion = await MajorVersionAsync(conn, ct)
        };

        // ---- phase 1: counts -----------------------------------------------------------------
        var countWatch = Stopwatch.StartNew();
        var objects = new List<(int Id, string Schema, string Name, ObjectKind Kind, bool Shipped)>();
        const string countSql = @"
SELECT o.object_id, s.name AS schema_name, o.name, RTRIM(o.type) AS type, o.is_ms_shipped
FROM sys.objects o
JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE o.type IN ('U','V','P','PC','FN','IF','TF','TR','SO','SN')";
        SqlGuard.AssertReadOnly(countSql);
        await using (var cmd = new SqlCommand(countSql, conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var kind = r.GetString(3) switch
                {
                    "U" => ObjectKind.Table,
                    "V" => ObjectKind.View,
                    "P" or "PC" => ObjectKind.Procedure,
                    "FN" or "IF" or "TF" => ObjectKind.Function,
                    "TR" => ObjectKind.Trigger,
                    "SO" => ObjectKind.Sequence,
                    "SN" => ObjectKind.Synonym,
                    _ => ObjectKind.Procedure
                };
                objects.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), kind, r.GetBoolean(4)));
            }
        }
        foreach (var o in objects)
        {
            snapshot.Objects[SchemaObject.SchemaKey(o.Kind, o.Schema, o.Name)] = new SchemaObject
            {
                Kind = o.Kind, Schema = o.Schema, Name = o.Name, IsMsShipped = o.Shipped
            };
        }
        var plain = objects.Select(o => (o.Id, o.Schema, o.Name, o.Kind)).ToList();
        var totals = objects.GroupBy(o => o.Kind).ToDictionary(g => g.Key, g => g.Count());
        snapshot.Stats.CountPhaseMs = countWatch.ElapsedMilliseconds;
        var total = objects.Count;
        var byKind = new System.Collections.Concurrent.ConcurrentDictionary<ObjectKind, int>();
        progress?.Report(new ReadProgress(side, "counts", 0, total, 0, null, new Dictionary<ObjectKind, int>()));

        // ---- phase 2: definitions in batches -------------------------------------------------
        var readWatch = Stopwatch.StartNew();
        int read = 0;
        var code = objects.Where(o => o.Kind is ObjectKind.Procedure or ObjectKind.View or ObjectKind.Function or ObjectKind.Trigger).ToList();
        var batches = Chunk(code, Math.Max(1, _options.BatchSize)).ToList();
        snapshot.Stats.Batches = batches.Count;

        var gate = new SemaphoreSlim(Math.Max(1, _options.MaxParallel));
        var tasks = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var defs = await ReadDefinitionsAsync(connectionString, batch.Select(b => b.Id).ToList(), ct);
                foreach (var o in batch)
                {
                    var obj = snapshot.Objects[SchemaObject.SchemaKey(o.Kind, o.Schema, o.Name)];
                    if (defs.TryGetValue(o.Id, out var d))
                    {
                        obj.SetDefinition(d, _options.IgnoreFormatting);
                        snapshot.Stats.Bytes += d.Length;
                    }
                    else
                    {
                        obj.Error = "The server returned no definition for this object.";
                    }
                }
            }
            catch (Exception ex)
            {
                foreach (var o in batch)
                    snapshot.Objects[SchemaObject.SchemaKey(o.Kind, o.Schema, o.Name)].Error = Trim(ex.Message);
            }
            finally
            {
                var done = Interlocked.Add(ref read, batch.Count);
                var bad = snapshot.Objects.Values.Count(o => o.Error != null);
                foreach (var group in batch.GroupBy(b => b.Kind))
                    byKind.AddOrUpdate(group.Key, group.Count(), (_, v) => v + group.Count());
                progress?.Report(new ReadProgress(side, "definitions", done, total, bad, batch[0].Kind,
                    new Dictionary<ObjectKind, int>(byKind)));
                gate.Release();
            }
        }).ToArray();
        await Task.WhenAll(tasks);

        // ---- phase 3: structural facts ------------------------------------------------------
        try
        {
            await ReadTablesAsync(conn, snapshot, plain, progress, side, ct);
            // sys.sequences does not exist before SQL Server 2012, and a 2008 server can hold no
            // sequence at all, so the read is skipped there instead of throwing.
            if (snapshot.MajorVersion >= 11) await ReadSequencesAsync(conn, snapshot, plain, ct);
            await ReadSynonymsAsync(conn, snapshot, plain, ct);
            await ReadPermissionsAsync(conn, snapshot, ct);
            await ReadDependenciesAsync(conn, snapshot, ct);
        }
        catch (Exception ex)
        {
            foreach (var o in snapshot.Objects.Values.Where(o => o.Kind == ObjectKind.Table && o.Facets.Count == 0))
                o.Error = Trim(ex.Message);
        }

        snapshot.Stats.ReadPhaseMs = readWatch.ElapsedMilliseconds;
        snapshot.Stats.ObjectsRead = snapshot.Objects.Values.Count(o => o.Error == null);
        snapshot.Stats.ObjectsFailed = snapshot.Objects.Values.Count(o => o.Error != null);
        snapshot.CompletedUtc = DateTime.UtcNow;
        var finalKinds = snapshot.Objects.Values.GroupBy(o => o.Kind).ToDictionary(g => g.Key, g => g.Count());
        progress?.Report(new ReadProgress(side, "done", snapshot.Objects.Count, snapshot.Objects.Count, snapshot.Stats.ObjectsFailed, null, finalKinds));
        return snapshot;
    }

    /// <summary>
    /// Real dependency edges, straight from the server's own catalog. The generator orders the script
    /// by these: a view over a view, a procedure over a function, or a table before the view that reads it.
    /// </summary>
    private static async Task ReadDependenciesAsync(SqlConnection conn, DatabaseSnapshot snapshot, CancellationToken ct)
    {
        const string sql = @"
SELECT LOWER(rs.name + '.' + ro.name) AS obj,
       LOWER(ISNULL(d.referenced_schema_name, 'dbo') + '.' + d.referenced_entity_name) AS dep
  FROM sys.sql_expression_dependencies d
  JOIN sys.objects ro ON ro.object_id = d.referencing_id
  JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
 WHERE d.referenced_id IS NOT NULL
   AND d.referenced_entity_name IS NOT NULL";
        SqlGuard.AssertReadOnly(sql);
        var byName = new Dictionary<string, List<SchemaObject>>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in snapshot.Objects.Values)
        {
            var key = o.DisplayName.ToLowerInvariant();
            if (!byName.TryGetValue(key, out var list)) byName[key] = list = new List<SchemaObject>();
            list.Add(o);
        }
        try
        {
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (await r.IsDBNullAsync(0, ct) || await r.IsDBNullAsync(1, ct)) continue;
                var obj = await r.GetFieldValueAsync<string>(0, ct);
                var dep = await r.GetFieldValueAsync<string>(1, ct);
                if (obj == null || dep == null) continue;
                if (byName.TryGetValue(obj, out var targets))
                    foreach (var t in targets) t.DependsOn.Add(dep);
            }
        }
        catch
        {
            // a server that refuses the dependency catalog still compares; the script just keeps type order
        }
    }

    private static async Task<Dictionary<int, string>> ReadDefinitionsAsync(string cs, List<int> ids, CancellationToken ct)
    {
        var result = new Dictionary<int, string>(ids.Count);
        await using var conn = await SqlSession.OpenAsync(cs, ct);
        var sql = "SELECT m.object_id, m.definition FROM sys.sql_modules m WHERE m.object_id IN (" +
                  string.Join(",", ids.Select((_, i) => "@p" + i)) + ")";
        SqlGuard.AssertReadOnly(sql);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        for (int i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("@p" + i, ids[i]);
        await using var r = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        while (await r.ReadAsync(ct))
        {
            if (await r.IsDBNullAsync(0, ct)) continue;
            result[r.GetInt32(0)] = await r.GetFieldValueAsync<string>(1, ct) ?? "";
        }
        return result;
    }

    private async Task ReadTablesAsync(SqlConnection conn, DatabaseSnapshot snapshot,
        List<(int Id, string Schema, string Name, ObjectKind Kind)> objects,
        IProgress<ReadProgress>? progress, string side, CancellationToken ct)
    {
        var tables = objects.Where(o => o.Kind == ObjectKind.Table).ToList();
        if (tables.Count == 0) return;
        var byId = tables.ToDictionary(t => t.Id);

        foreach (var batch in Chunk(tables, 500))
        {
            var ids = batch.Select(b => b.Id).ToList();
            var inList = string.Join(",", ids.Select((_, i) => "@p" + i));
            SqlParameter[] P(SqlCommand c) => ids.Select((id, i) => new SqlParameter("@p" + i, id)).ToArray();

            var columnsSql = $@"
SELECT c.object_id, c.column_id, c.name, ty.name, c.max_length, c.precision, c.scale,
       c.is_nullable, c.is_identity, c.is_computed, c.collation_name, c.is_rowguidcol, c.is_sparse,
       dc.name, dc.definition, cc.definition, cc.is_persisted, ic.seed_value, ic.increment_value
FROM sys.columns c
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
WHERE c.object_id IN ({inList})
ORDER BY c.object_id, c.column_id";
            SqlGuard.AssertReadOnly(columnsSql);
            await using (var cmd = new SqlCommand(columnsSql, conn))
            {
                foreach (var p in P(cmd)) cmd.Parameters.Add(p);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var obj = ObjectOf(snapshot, byId[r.GetInt32(0)]);
                    var column = r.GetString(2);
                    var typeText = FormatType(r.GetString(3), r.GetInt16(4), (byte)r.GetByte(5), (byte)r.GetByte(6));
                    var nullability = r.GetBoolean(7) ? "NULL" : "NOT NULL";
                    string text;
                    if (r.GetBoolean(9) && !await r.IsDBNullAsync(14, ct))
                    {
                        text = "AS " + r.GetString(14) + (r.GetBoolean(15) ? " PERSISTED" : "");
                    }
                    else
                    {
                        text = typeText + " " + nullability;
                        if (r.GetBoolean(8) && !await r.IsDBNullAsync(16, ct))
                            text += " IDENTITY(" + Convert.ToString(r.GetValue(16)) + "," + Convert.ToString(r.GetValue(17)) + ")";
                        if (r.GetBoolean(11)) text += " ROWGUIDCOL";
                        if (r.GetBoolean(12)) text += " SPARSE";
                    }
                    obj.Facets["column:" + column] = text;
                    obj.FacetGroups["column:" + column] = "Columns";
                    obj.FacetOrder["column:" + column] = r.GetInt32(1);

                    if (!await r.IsDBNullAsync(13, ct) && !await r.IsDBNullAsync(14, ct) && r.GetBoolean(9) == false)
                    {
                        var dfName = r.GetString(13);
                        obj.Facets["default:" + dfName] = "DEFAULT " + r.GetString(14) + " FOR [" + column.Replace("]", "]]") + "]";
                        obj.FacetGroups["default:" + dfName] = "Defaults";
                    }
                }
            }

            var indexSql = $@"
SELECT i.object_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
       i.has_filter, i.filter_definition,
       STUFF((SELECT ', ' + c.name + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE ' ASC' END
              FROM sys.index_columns ic
              JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
              ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '') AS key_columns,
       STUFF((SELECT ', ' + c.name
              FROM sys.index_columns ic
              JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
              ORDER BY ic.index_column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '') AS included_columns
FROM sys.indexes i
WHERE i.object_id IN ({inList}) AND i.type > 0 AND i.is_hypothetical = 0
ORDER BY i.object_id, i.index_id";
            SqlGuard.AssertReadOnly(indexSql);
            await using (var cmd = new SqlCommand(indexSql, conn))
            {
                foreach (var p in P(cmd)) cmd.Parameters.Add(p);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var obj = ObjectOf(snapshot, byId[r.GetInt32(0)]);
                    var name = await r.IsDBNullAsync(1, ct) ? null : r.GetString(1);
                    if (name == null) continue;
                    var keys = await r.IsDBNullAsync(8, ct) ? "" : r.GetString(8);
                    var included = await r.IsDBNullAsync(9, ct) ? "" : r.GetString(9);
                    var unique = r.GetBoolean(3);
                    var typeDesc = r.GetString(2);
                    var filter = await r.IsDBNullAsync(6, ct) ? null : (r.GetBoolean(6) ? r.GetString(7) : null);

                    if (r.GetBoolean(4))
                    {
                        obj.Facets["pk:" + name] = "PRIMARY KEY " + typeDesc + " (" + keys + ")";
                        obj.FacetGroups["pk:" + name] = "Keys";
                    }
                    else if (r.GetBoolean(5))
                    {
                        obj.Facets["uq:" + name] = "UNIQUE " + typeDesc + " (" + keys + ")";
                        obj.FacetGroups["uq:" + name] = "Keys";
                    }
                    else
                    {
                        var text = (unique ? "UNIQUE " : "") + typeDesc + " INDEX [" + name.Replace("]", "]]") + "] (" + keys + ")" +
                                   (included.Length > 0 ? " INCLUDE (" + included + ")" : "") +
                                   (filter != null ? " WHERE " + filter : "");
                        obj.Facets["index:" + name] = text;
                        obj.FacetGroups["index:" + name] = "Indexes";
                    }
                }
            }

            var fkSql = $@"
SELECT fk.parent_object_id, fk.name,
       STUFF((SELECT ', ' + c.name FROM sys.foreign_key_columns fkc
              JOIN sys.columns c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id
              WHERE fkc.constraint_object_id = fk.object_id ORDER BY fkc.constraint_column_id
              FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '') AS cols,
       QUOTENAME(OBJECT_SCHEMA_NAME(fk.referenced_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.referenced_object_id)) AS ref_table,
       STUFF((SELECT ', ' + c.name FROM sys.foreign_key_columns fkc
              JOIN sys.columns c ON c.object_id = fkc.referenced_object_id AND c.column_id = fkc.referenced_column_id
              WHERE fkc.constraint_object_id = fk.object_id ORDER BY fkc.constraint_column_id
              FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '') AS ref_cols,
       fk.delete_referential_action_desc, fk.update_referential_action_desc, fk.is_disabled, fk.is_not_trusted
FROM sys.foreign_keys fk
WHERE fk.parent_object_id IN ({inList})";
            SqlGuard.AssertReadOnly(fkSql);
            await using (var cmd = new SqlCommand(fkSql, conn))
            {
                foreach (var p in P(cmd)) cmd.Parameters.Add(p);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var obj = ObjectOf(snapshot, byId[r.GetInt32(0)]);
                    var name = r.GetString(1);
                    var text = "FOREIGN KEY (" + r.GetString(2) + ") REFERENCES " + r.GetString(3) + " (" + r.GetString(4) + ")";
                    if (!r.GetString(5).Equals("NO_ACTION", StringComparison.OrdinalIgnoreCase)) text += " ON DELETE " + r.GetString(5).Replace('_', ' ');
                    if (!r.GetString(6).Equals("NO_ACTION", StringComparison.OrdinalIgnoreCase)) text += " ON UPDATE " + r.GetString(6).Replace('_', ' ');
                    obj.Facets["fk:" + name] = text;
                    obj.FacetGroups["fk:" + name] = "Foreign keys";
                }
            }

            var checkSql = $@"
SELECT cc.parent_object_id, cc.name, cc.definition, cc.is_disabled, cc.is_not_trusted
FROM sys.check_constraints cc
WHERE cc.parent_object_id IN ({inList})";
            SqlGuard.AssertReadOnly(checkSql);
            await using (var cmd = new SqlCommand(checkSql, conn))
            {
                foreach (var p in P(cmd)) cmd.Parameters.Add(p);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var obj = ObjectOf(snapshot, byId[r.GetInt32(0)]);
                    var name = r.GetString(1);
                    obj.Facets["check:" + name] = "CHECK " + r.GetString(2);
                    obj.FacetGroups["check:" + name] = "Check constraints";
                }
            }
        }

        progress?.Report(new ReadProgress(side, "tables", tables.Count, snapshot.Objects.Count, 0, ObjectKind.Table, new Dictionary<ObjectKind, int>()));
    }

    private static async Task ReadSequencesAsync(SqlConnection conn, DatabaseSnapshot snapshot,
        List<(int Id, string Schema, string Name, ObjectKind Kind)> objects, CancellationToken ct)
    {
        // sys.sequences does not exist before SQL Server 2012: on a 2008 server this read is skipped
        // rather than thrown, and a 2008 server cannot hold a sequence for it to find anyway.
        var majorVersion = snapshot.MajorVersion;
        if (majorVersion < 11) return;
        foreach (var seq in objects.Where(o => o.Kind == ObjectKind.Sequence))
        {
            var obj = snapshot.Objects[SchemaObject.SchemaKey(seq.Kind, seq.Schema, seq.Name)];
            const string seqSql = @"
SELECT TYPE_NAME(s.user_type_id), s.start_value, s.increment, s.minimum_value, s.maximum_value, s.is_cycling, s.cache_size
FROM sys.sequences s
JOIN sys.schemas sc ON sc.schema_id = s.schema_id
WHERE s.object_id = @id";
            SqlGuard.AssertReadOnly(seqSql);
            await using var cmd = new SqlCommand(seqSql, conn);
            cmd.Parameters.AddWithValue("@id", seq.Id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                var typeName = r.IsDBNull(0) ? "bigint" : Convert.ToString(r.GetValue(0)) ?? "bigint";
                var text = $"CREATE SEQUENCE [{seq.Schema}].[{seq.Name}] AS {typeName} START WITH {r.GetValue(1)} INCREMENT BY {r.GetValue(2)} " +
                           $"MINVALUE {r.GetValue(3)} MAXVALUE {r.GetValue(4)} " +
                           (r.GetBoolean(5) ? "CYCLE" : "NO CYCLE") + (r.IsDBNull(6) ? "" : " CACHE " + r.GetValue(6));
                obj.Facets["definition"] = text;
                obj.FacetGroups["definition"] = "Definition";
            }
        }
    }

    private static async Task ReadSynonymsAsync(SqlConnection conn, DatabaseSnapshot snapshot,
        List<(int Id, string Schema, string Name, ObjectKind Kind)> objects, CancellationToken ct)
    {
        foreach (var syn in objects.Where(o => o.Kind == ObjectKind.Synonym))
        {
            var obj = snapshot.Objects[SchemaObject.SchemaKey(syn.Kind, syn.Schema, syn.Name)];
            const string synSql = "SELECT base_object_name FROM sys.synonyms WHERE object_id = @id";
            SqlGuard.AssertReadOnly(synSql);
            await using var cmd = new SqlCommand(synSql, conn);
            cmd.Parameters.AddWithValue("@id", syn.Id);
            var baseName = await cmd.ExecuteScalarAsync(ct) as string;
            if (baseName != null)
            {
                obj.Facets["definition"] = baseName;
                obj.FacetGroups["definition"] = "Definition";
            }
        }
    }

    private static async Task ReadPermissionsAsync(SqlConnection conn, DatabaseSnapshot snapshot, CancellationToken ct)
    {
        const string permSql = @"
SELECT pr.name, p.permission_name, p.state_desc, p.class_desc,
       OBJECT_SCHEMA_NAME(p.major_id) AS obj_schema, OBJECT_NAME(p.major_id) AS obj_name,
       SCHEMA_NAME(p.major_id) AS schema_name
FROM sys.database_permissions p
JOIN sys.database_principals pr ON pr.principal_id = p.grantee_principal_id
WHERE p.class IN (1, 3)
  AND pr.name NOT IN ('public', 'guest')
  AND pr.type IN ('S','U','G','R','E','X')";
        SqlGuard.AssertReadOnly(permSql);
        await using var cmd = new SqlCommand(permSql, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var principal = r.GetString(0);
            var permission = r.GetString(1);
            var state = r.GetString(2);
            var objSchema = r.IsDBNull(4) ? null : r.GetString(4);
            var objName = r.IsDBNull(5) ? null : r.GetString(5);
            var schemaName = r.IsDBNull(6) ? null : r.GetString(6);
            var target = objName != null ? $"[{objSchema}].[{objName}]" : schemaName != null ? $"[{schemaName}]" : "DATABASE";
            var key = permission + "|" + target + "|" + principal + "|" + state;
            var obj = new SchemaObject { Kind = ObjectKind.Permission, Schema = principal, Name = key };
            obj.Facets["definition"] = state + " " + permission + " ON " + target + " TO [" + principal.Replace("]", "]]") + "]";
            obj.FacetGroups["definition"] = "Definition";
            snapshot.Objects[obj.Key] = obj;
        }
    }

    private static SchemaObject ObjectOf(DatabaseSnapshot snapshot, (int Id, string Schema, string Name, ObjectKind Kind) o)
        => snapshot.Objects[SchemaObject.SchemaKey(o.Kind, o.Schema, o.Name)];

    private static IEnumerable<List<T>> Chunk<T>(List<T> all, int size)
    {
        for (int i = 0; i < all.Count; i += size)
            yield return all.GetRange(i, Math.Min(size, all.Count - i));
    }

    /// SERVERPROPERTY('ProductMajorVersion') only exists from SQL Server 2012, so the version is read
    /// from ProductVersion, which every server since 2005 answers, and the major is the first part.
    private static async Task<int> MajorVersionAsync(SqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"SELECT CONVERT(nvarchar(40), SERVERPROPERTY('ProductVersion'))", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return 0;
        var version = r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0)) ?? "";
        return int.TryParse(version.Split('.').FirstOrDefault(), out var major) ? major : 0;
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;

    public static string FormatType(string name, short maxLength, byte precision, byte scale)
    {
        return name.ToLowerInvariant() switch
        {
            "char" or "varchar" or "binary" or "varbinary" =>
                name + "(" + (maxLength == -1 ? "max" : maxLength.ToString()) + ")",
            "nchar" or "nvarchar" =>
                name + "(" + (maxLength == -1 ? "max" : (maxLength / 2).ToString()) + ")",
            "decimal" or "numeric" => name + "(" + precision + "," + scale + ")",
            "datetime2" or "time" or "datetimeoffset" => name + "(" + scale + ")",
            _ => name
        };
    }
}
