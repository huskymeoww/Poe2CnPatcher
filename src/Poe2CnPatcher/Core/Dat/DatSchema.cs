using System.Text.Json;
using System.Text.Json.Serialization;

namespace Poe2CnPatcher.Core.Dat;

public sealed class DatSchemaDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; }

    [JsonPropertyName("tables")]
    public List<DatTableSchema> Tables { get; set; } = [];
}

public sealed class DatTableSchema
{
    [JsonPropertyName("validFor")]
    public int ValidFor { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("columns")]
    public List<DatColumnSchema> Columns { get; set; } = [];
}

public sealed class DatColumnReferenceSchema
{
    [JsonPropertyName("table")]
    public string? Table { get; set; }
}

public sealed class DatColumnSchema
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("array")]
    public bool Array { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("unique")]
    public bool Unique { get; set; }

    [JsonPropertyName("localized")]
    public bool Localized { get; set; }

    [JsonPropertyName("interval")]
    public bool Interval { get; set; }

    [JsonPropertyName("file")]
    public string? File { get; set; }

    [JsonPropertyName("files")]
    public List<string>? Files { get; set; }

    [JsonPropertyName("references")]
    public DatColumnReferenceSchema? References { get; set; }
}

public sealed record ResolvedColumn(
    int Index,
    string Name,
    string Type,
    bool IsArray,
    bool IsUnique,
    bool IsLocalized,
    bool IsInterval,
    bool IsFilePath,
    int Offset,
    int ByteSize,
    string? ReferencedTable = null);

public sealed class ResolvedTableSchema
{
    public required string Name { get; init; }
    public required int RowWidth { get; init; }
    public required IReadOnlyList<ResolvedColumn> Columns { get; init; }
}

public sealed class DatSchemaRegistry
{
    private readonly Dictionary<string, ResolvedTableSchema> _tables = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _tables.Count;

    public static DatSchemaRegistry LoadFromFile(string schemaJsonPath)
    {
        if (!File.Exists(schemaJsonPath))
        {
            throw new FileNotFoundException($"未找到 dat-schema 文件: {schemaJsonPath}", schemaJsonPath);
        }

        string json = File.ReadAllText(schemaJsonPath);
        return LoadFromJson(json);
    }

    public static DatSchemaRegistry LoadFromJson(string json)
    {
        DatSchemaDocument doc = JsonSerializer.Deserialize<DatSchemaDocument>(json)
            ?? throw new InvalidDataException("无法反序列化 schema.min.json");

        DatSchemaRegistry registry = new();
        foreach (DatTableSchema table in doc.Tables)
        {
            if ((table.ValidFor & 2) == 0)
            {
                continue;
            }

            ResolvedTableSchema resolved = ResolveTable(table);
            if (!registry._tables.ContainsKey(table.Name) || table.ValidFor == 2)
            {
                registry._tables[table.Name] = resolved;
            }
        }

        return registry;
    }

    public bool TryGetTable(string tableName, out ResolvedTableSchema? schema)
        => _tables.TryGetValue(tableName, out schema);

    public static int GetColumnByteSize(DatColumnSchema col)
    {
        if (col.Array)
        {
            return 16;
        }

        int baseSize = col.Type switch
        {
            "bool" or "i8" or "u8" => 1,
            "i16" or "u16" => 2,
            "i32" or "u32" or "f32" or "enumrow" => 4,
            "i64" or "u64" or "f64" or "string" or "row" => 8,
            "foreignrow" => 16,
            _ => throw new NotSupportedException($"未知的 dat-schema 列类型: {col.Type}")
        };

        return col.Interval ? baseSize * 2 : baseSize;
    }

    private static ResolvedTableSchema ResolveTable(DatTableSchema table)
    {
        List<ResolvedColumn> resolvedCols = new(table.Columns.Count);
        int offset = 0;

        for (int i = 0; i < table.Columns.Count; i++)
        {
            DatColumnSchema col = table.Columns[i];
            int size = GetColumnByteSize(col);
            bool isFilePath = !string.IsNullOrEmpty(col.File) || (col.Files != null && col.Files.Count > 0);
            resolvedCols.Add(new ResolvedColumn(
                Index: i,
                Name: string.IsNullOrWhiteSpace(col.Name) ? $"_col{i}" : col.Name!,
                Type: col.Type,
                IsArray: col.Array,
                IsUnique: col.Unique,
                IsLocalized: col.Localized,
                IsInterval: col.Interval,
                IsFilePath: isFilePath,
                Offset: offset,
                ByteSize: size,
                ReferencedTable: col.References?.Table));
            offset += size;
        }

        return new ResolvedTableSchema
        {
            Name = table.Name,
            RowWidth = offset,
            Columns = resolvedCols
        };
    }
}
