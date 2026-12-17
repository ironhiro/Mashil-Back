using Mashil.Domain;
using Mashil.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Mashil.Import;

/// <summary>
/// 성공한 실행 직후에만 호출한다 (DATA-15). 검증을 통과한 "전체" 파일 기준이라야 누락을 믿을 수 있다.
/// <list type="number">
/// <item>이번 파일에 없던 원본 행: 연속 누락 +1</item>
/// <item>다시 나타난 화장실: Missing·Removed → Active. 공식 목록을 그대로 따른다 (관리자가 상태를 정한 곳은 제외)</item>
/// <item>원본에서 빠진 화장실과, 원본이 아예 없는 이전 임포트 행: Active → Missing (지도에는 계속 보임)</item>
/// <item>연속 누락이 기준 이상: Removed. 단 한 번에 기준 비율을 넘거나 한 지자체의 대부분이면 보류 (PendingApproval)</item>
/// </list>
/// 이전 임포트 행(원본 없음)은 자동으로 Removed 하지 않는다 — 출처가 달라 판단은 관리자 몫.
/// 상태 오버라이드가 있는 화장실은 건드리지 않는다.
/// </summary>
public static class MissingRecordProcessor
{
    public static async Task ProcessAsync(MashilDbContext db, int sourceId, ImportRun run, ImportPolicy policy, CancellationToken ct)
    {
        var runId = run.Id;

        await db.RawToiletRecords
            .Where(r => r.SourceId == sourceId && r.LastImportRunId != runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ConsecutiveMissing, r => r.ConsecutiveMissing + 1), ct);

        var noStatusOverride = NoStatusOverride(db);

        run.RestoredRows = await SetStatusAsync(db, run, ImportChangeKind.Restored, ToiletStatus.Active, db.Toilets
            .Where(t => t.Status == ToiletStatus.Missing || t.Status == ToiletStatus.Removed)
            .Where(t => db.RawToiletRecords.Any(r => r.ToiletId == t.Id && r.SourceId == sourceId && r.LastImportRunId == runId))
            .Where(noStatusOverride), ct);

        var missingFromSource = await SetStatusAsync(db, run, ImportChangeKind.Missing, ToiletStatus.Missing, db.Toilets
            .Where(t => t.Status == ToiletStatus.Active && t.Origin == ToiletOrigin.PublicData)
            .Where(t => db.RawToiletRecords.Any(r => r.ToiletId == t.Id && r.SourceId == sourceId && r.ConsecutiveMissing >= 1))
            .Where(noStatusOverride), ct);

        var legacy = await SetStatusAsync(db, run, ImportChangeKind.Missing, ToiletStatus.Missing, db.Toilets
            .Where(t => t.Status == ToiletStatus.Active && t.Origin == ToiletOrigin.PublicData)
            .Where(t => !db.RawToiletRecords.Any(r => r.ToiletId == t.Id))
            .Where(noStatusOverride), ct);

        run.MissingRows = missingFromSource + legacy;

        var candidates = RemovalCandidates(db, sourceId, policy);
        run.RemovalCandidates = await candidates.CountAsync(ct);

        var sourceRows = Math.Max(1, run.TotalRows - run.SkippedRows);
        if (run.RemovalCandidates > sourceRows * policy.MaxRemovalRatio)
        {
            run.Status = ImportRunStatus.PendingApproval;
            run.Message = $"삭제 대상 {run.RemovalCandidates:N0}건이 기준({policy.MaxRemovalRatio:P0})을 넘어 관리자 승인 대기";
            return;
        }

        var regions = await RegionsLosingMostAsync(db, candidates, policy, ct);
        if (regions.Count > 0)
        {
            run.Status = ImportRunStatus.PendingApproval;
            run.Message = $"삭제 대상 {run.RemovalCandidates:N0}건 중 한 지자체의 대부분이 빠져 관리자 승인 대기: "
                + string.Join(", ", regions.Take(3)) + (regions.Count > 3 ? $" 외 {regions.Count - 3}곳" : "");
            return;
        }

        if (run.RemovalCandidates > 0)
            run.RemovedRows = await SetStatusAsync(db, run, ImportChangeKind.Removed, ToiletStatus.Removed, candidates, ct);
    }

    /// <summary>
    /// 이번 삭제로 절반 넘게 사라지는 지자체 ("경기도 이천시 4070000 206/206"). 전체 비율로는 작은 시군구가 통째로 빠져도
    /// 걸리지 않는다 (2026-12-16 운영: 이천시 206곳이 승인 없이 삭제됨).
    /// </summary>
    private static async Task<List<string>> RegionsLosingMostAsync(MashilDbContext db, IQueryable<Toilet> candidates, ImportPolicy policy, CancellationToken ct)
    {
        var losing = await candidates
            .Where(t => t.LocalGovCode != 0)
            .GroupBy(t => t.LocalGovCode)
            .Select(g => new { Code = g.Key, Count = g.Count(), Address = g.Max(t => t.RoadAddress ?? t.LotAddress) })
            .Where(g => g.Count >= policy.RegionRemovalMinCount)
            .ToListAsync(ct);
        if (losing.Count == 0) return [];

        var codes = losing.Select(g => g.Code).ToList();
        var totals = await db.Toilets
            .Where(t => codes.Contains(t.LocalGovCode) && t.Status != ToiletStatus.Removed && t.Origin == ToiletOrigin.PublicData)
            .GroupBy(t => t.LocalGovCode)
            .Select(g => new { Code = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Code, g => g.Count, ct);

        return losing
            .Where(g => g.Count > totals[g.Code] * policy.MaxRegionRemovalRatio)
            .OrderByDescending(g => g.Count)
            .Select(g => $"{RegionName(g.Address)} {g.Code} {g.Count}/{totals[g.Code]}".TrimStart())
            .ToList();
    }

    /// <summary>주소의 앞 두 마디 ("경기도 이천시"). 알림에서 알아보기 위한 표시용.</summary>
    private static string RegionName(string? address) =>
        string.Join(' ', (address ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));

    /// <summary>
    /// 상태를 바꾸고 바뀐 화장실을 <see cref="ImportRowChange"/> 로 남긴다 (DATA-23).
    /// 대상을 먼저 읽고 Id 로 갱신하므로, 같은 트랜잭션 안에서 호출해야 읽은 뒤 바뀐 행을 놓치지 않는다 (임포트 락이 다른 임포트는 막음).
    /// </summary>
    private static async Task<int> SetStatusAsync(MashilDbContext db, ImportRun run, ImportChangeKind kind, ToiletStatus status,
        IQueryable<Toilet> targets, CancellationToken ct)
    {
        var rows = await targets.Select(t => new { t.Id, t.ManagementNo }).ToListAsync(ct);
        if (rows.Count == 0) return 0;

        var now = DateTime.UtcNow;
        foreach (var chunk in rows.Chunk(5000))
        {
            var ids = chunk.Select(r => r.Id).ToList();
            await db.Toilets.Where(t => ids.Contains(t.Id)).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status), ct);
            db.ImportRowChanges.AddRange(chunk.Select(r => new ImportRowChange
            {
                RunId = run.Id, SourceKey = r.ManagementNo, ToiletId = r.Id, Kind = kind, CreatedAt = now,
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        return rows.Count;
    }

    /// <summary>보류된 삭제를 관리자가 승인. 가장 최근 실행이 PendingApproval 일 때만.</summary>
    public static async Task<int> ApprovePendingRemovalsAsync(MashilDbContext db, long runId, ImportPolicy policy, CancellationToken ct)
    {
        var run = await db.ImportRuns.SingleAsync(r => r.Id == runId, ct);
        if (run.Status != ImportRunStatus.PendingApproval)
            throw new InvalidOperationException($"run #{runId} 는 승인 대기 상태가 아닙니다 ({run.Status})");

        var newer = await db.ImportRuns.AnyAsync(r => r.SourceId == run.SourceId && r.Id > run.Id
            && (r.Status == ImportRunStatus.Succeeded || r.Status == ImportRunStatus.PendingApproval || r.Status == ImportRunStatus.Running), ct);
        if (newer)
            throw new InvalidOperationException($"run #{runId} 이후 새 실행이 있어 승인할 수 없습니다. 최신 실행을 확인하세요.");

        var removed = await SetStatusAsync(db, run, ImportChangeKind.Removed, ToiletStatus.Removed, RemovalCandidates(db, run.SourceId, policy), ct);

        db.ImportRuns.Attach(run);
        run.RemovedRows = removed;
        run.Status = ImportRunStatus.Succeeded;
        run.Message = $"관리자 승인으로 {removed:N0}건 Removed";
        await db.SaveChangesAsync(ct);
        return removed;
    }

    /// <summary>
    /// 보류된 삭제를 관리자가 거부. 대상의 연속 누락 횟수를 0으로 되돌려 Removed 로 바꾸지 않는다 (Missing 표시는 유지,
    /// 원본에 다시 나타나면 Active). 계속 빠져 있으면 기준 횟수만큼 더 누락된 뒤 다시 후보가 된다.
    /// </summary>
    public static async Task<int> RejectPendingRemovalsAsync(MashilDbContext db, long runId, ImportPolicy policy, CancellationToken ct)
    {
        var run = await db.ImportRuns.SingleAsync(r => r.Id == runId, ct);
        if (run.Status != ImportRunStatus.PendingApproval)
            throw new InvalidOperationException($"run #{runId} 는 승인 대기 상태가 아닙니다 ({run.Status})");

        var candidateIds = RemovalCandidates(db, run.SourceId, policy).Select(t => t.Id);
        var reset = await db.RawToiletRecords
            .Where(r => r.SourceId == run.SourceId && r.ToiletId != null && candidateIds.Contains(r.ToiletId!.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ConsecutiveMissing, 0), ct);

        run.RemovedRows = 0;
        run.Status = ImportRunStatus.Succeeded;
        run.Message = $"관리자가 삭제를 거부함: 대상 {reset:N0}건의 연속 누락 횟수를 되돌림 (Missing 유지)";
        await db.SaveChangesAsync(ct);
        return reset;
    }

    private static IQueryable<Toilet> RemovalCandidates(MashilDbContext db, int sourceId, ImportPolicy policy) =>
        db.Toilets
            .Where(t => t.Status != ToiletStatus.Removed && t.Origin == ToiletOrigin.PublicData)
            .Where(t => db.RawToiletRecords.Any(r => r.ToiletId == t.Id && r.SourceId == sourceId && r.ConsecutiveMissing >= policy.RemoveAfterMisses))
            .Where(NoStatusOverride(db));

    private static System.Linq.Expressions.Expression<Func<Toilet, bool>> NoStatusOverride(MashilDbContext db) =>
        t => !db.ToiletOverrides.Any(o => o.ToiletId == t.Id && o.IsActive && o.FieldName == OverrideFields.Status);
}
