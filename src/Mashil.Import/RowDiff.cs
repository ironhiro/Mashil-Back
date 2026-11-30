using System.Text.Json;
using Mashil.Domain;

namespace Mashil.Import;

/// <summary>저장된 원본 행과 새 행의 컬럼별 차이 (DATA-23).</summary>
public static class RowDiff
{
    public sealed record Change(string? Before, string? After);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>값이 다른 컬럼. 한쪽에만 있는 컬럼도 포함 (헤더가 늘거나 준 경우).</summary>
    public static SortedDictionary<string, Change> Compare(IReadOnlyDictionary<string, string?> before, IReadOnlyDictionary<string, string?> after)
    {
        var diff = new SortedDictionary<string, Change>(StringComparer.Ordinal);
        foreach (var (k, v) in after)
        {
            var old = before.TryGetValue(k, out var b) ? b : null;
            if (!string.Equals(old, v, StringComparison.Ordinal)) diff[k] = new Change(old, v);
        }
        foreach (var (k, v) in before)
            if (!after.ContainsKey(k) && v is not null) diff[k] = new Change(v, null);
        return diff;
    }

    public static IReadOnlyDictionary<string, string?> ParsePayload(string payloadJson) =>
        JsonSerializer.Deserialize<Dictionary<string, string?>>(payloadJson) ?? [];

    /// <summary>바뀐 컬럼이 전부 메타 헤더면 <see cref="ImportChangeKind.MetadataOnly"/>.</summary>
    public static ImportChangeKind KindOf(IReadOnlyDictionary<string, Change> diff, IReadOnlySet<string> metadataHeaders) =>
        diff.Keys.All(metadataHeaders.Contains) ? ImportChangeKind.MetadataOnly : ImportChangeKind.Updated;

    public static string ToJson(IReadOnlyDictionary<string, Change> diff) =>
        JsonSerializer.Serialize(diff.ToDictionary(kv => kv.Key, kv => new { before = kv.Value.Before, after = kv.Value.After }), JsonOptions);

    public static IReadOnlyDictionary<string, Change> FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new Dictionary<string, Change>();
        var raw = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string?>>>(json) ?? [];
        return raw.ToDictionary(kv => kv.Key,
            kv => new Change(kv.Value.GetValueOrDefault("before"), kv.Value.GetValueOrDefault("after")), StringComparer.Ordinal);
    }
}
