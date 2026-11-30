using System.Text.Json;
using PrintLogApi.Serialization;

namespace PrintLogApi.YearRecaps;

/// <summary>The stored JSON of a recap and of the community row, through the source-generated context (camelCase).</summary>
public static class YearRecapJson
{
    public static string Write(YearRecapStats stats) => JsonSerializer.Serialize(stats, PrintLogJsonSerializerContext.Default.YearRecapStats);

    public static YearRecapStats? ReadStats(string json) => JsonSerializer.Deserialize(json, PrintLogJsonSerializerContext.Default.YearRecapStats);

    public static string Write(YearRecapCommunityStats stats) => JsonSerializer.Serialize(stats, PrintLogJsonSerializerContext.Default.YearRecapCommunityStats);

    public static YearRecapCommunityStats? ReadCommunity(string json) => JsonSerializer.Deserialize(json, PrintLogJsonSerializerContext.Default.YearRecapCommunityStats);
}
