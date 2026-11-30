using System.Text;
using Mashil.Domain;
using Mashil.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mashil.Import;

/// <summary>
/// 실행 1회의 변경 내역을 알림 본문용 몇 줄로 (DATA-23). 전체 목록은 관리자 API <c>/api/admin/import-runs/{id}/changes</c>.
/// </summary>
public static class ImportChangeSummary
{
    /// <summary>Discord 메시지 한도 2,000자. 앞의 요약 줄을 위해 여유를 둔다.</summary>
    public const int MaxLength = 1700;

    private const int PerKind = 5;
    private const int MaxValue = 30;

    public static async Task<string> BuildAsync(MashilDbContext db, long runId, IReadOnlySet<string> metadataHeaders, CancellationToken ct)
    {
        var rows = await db.ImportRowChanges.AsNoTracking()
            .Where(c => c.RunId == runId && c.Kind != ImportChangeKind.MetadataOnly)
            .OrderBy(c => c.Id)
            .Select(c => new
            {
                c.Kind, c.SourceKey, c.ChangesJson,
                Name = db.Toilets.Where(t => t.Id == c.ToiletId).Select(t => t.Name).FirstOrDefault(),
            })
            .ToListAsync(ct);
        if (rows.Count == 0) return "";

        var sb = new StringBuilder();

        var updated = rows.Where(r => r.Kind == ImportChangeKind.Updated)
            .Select(r => (r.SourceKey, r.Name, Diff: RowDiff.FromJson(r.ChangesJson)
                .Where(kv => !metadataHeaders.Contains(kv.Key)).ToList()))
            .ToList();
        var fieldCounts = updated.SelectMany(u => u.Diff.Select(d => d.Key))
            .GroupBy(k => k).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}").ToList();
        if (fieldCounts.Count > 0) sb.Append("바뀐 항목: ").AppendJoin(" · ", fieldCounts).Append('\n');

        foreach (var (kind, label) in new[]
                 {
                     (ImportChangeKind.Inserted, "신규"), (ImportChangeKind.Updated, "변경"), (ImportChangeKind.Missing, "누락"),
                     (ImportChangeKind.Restored, "복귀"), (ImportChangeKind.Removed, "삭제"),
                 })
        {
            var ofKind = rows.Where(r => r.Kind == kind).ToList();
            if (ofKind.Count == 0) continue;
            sb.Append(label).Append('\n');
            foreach (var r in ofKind.Take(PerKind))
            {
                sb.Append("· ").Append(Place(r.Name, r.SourceKey));
                if (kind == ImportChangeKind.Updated)
                {
                    var diff = updated.First(u => u.SourceKey == r.SourceKey).Diff;
                    sb.Append(": ").AppendJoin(", ", diff.Select(d => $"{d.Key} {Quote(d.Value.Before)} → {Quote(d.Value.After)}"));
                }
                sb.Append('\n');
            }
            if (ofKind.Count > PerKind) sb.Append("· 외 ").Append(ofKind.Count - PerKind).Append("건\n");
        }

        var text = sb.ToString().TrimEnd();
        return text.Length <= MaxLength ? text : text[..MaxLength] + "…";
    }

    private static string Place(string? name, string key) => string.IsNullOrWhiteSpace(name) ? key : $"{name} ({key})";

    private static string Quote(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "(빈 값)";
        v = v.Trim();
        return "'" + (v.Length > MaxValue ? v[..MaxValue] + "…" : v) + "'";
    }
}
