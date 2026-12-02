using Mashil.Domain;
using Mashil.Import.LocalData;
using Mashil.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Mashil.Import;

/// <summary>
/// 일일 갱신 1회 (DATA-18, SD-12): 다운로드 → 임포트 → 결과별 알림 → 신선도 확인.
/// 스케줄은 호스트(Mashil.Worker)가 정한다. 이 클래스는 한 번 실행만 책임진다.
/// </summary>
public sealed class DailyImportJob(
    MashilDbContext db,
    LocalDataFileFetcher fetcher,
    IAlertNotifier alerts,
    ImportPolicy policy,
    ILogger<DailyImportJob> logger,
    TimeProvider? clock = null)
{
    /// <summary>마지막 성공이 이보다 오래되면 경고 (NFR-14).</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromHours(48);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ImportRun?> ExecuteOnceAsync(string sourceCode, ImportTrigger trigger, CancellationToken ct)
    {
        var source = await db.DataSources.AsNoTracking().SingleAsync(s => s.Code == sourceCode, ct);

        SourceFile file;
        try
        {
            logger.LogInformation("{Source} 다운로드 시작", sourceCode);
            file = await fetcher.FetchAsync(source, ct);
            logger.LogInformation("다운로드 완료: {Name} {Bytes:N0} bytes, {Encoding}", file.FileName, file.Bytes.LongLength, file.Encoding.ToLabel());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var run = await RecordFetchFailureAsync(source.Id, trigger, ex, ct);
            await alerts.NotifyAsync(AlertLevel.Error, "공중화장실 데이터 다운로드 실패",
                $"{ex.Message}\n기존 데이터를 유지합니다. 관리자 화면에서 파일을 직접 올려 처리할 수 있습니다.", ct);
            await CheckStalenessAsync(source.Id, ct);
            return run;
        }

        ImportRun result;
        try
        {
            result = await new ImportRunner(db, policy, _clock).RunAsync(sourceCode, file, trigger, ct: ct);
        }
        catch (ImportBusyException ex)
        {
            logger.LogInformation("{Message} — 이번 회차는 건너뜀", ex.Message);
            // 건너뛴 회차에도 신선도는 본다. 잠금이 풀리지 않아 매번 건너뛰면 아무 알림 없이 데이터가 낡는다
            await CheckStalenessAsync(source.Id, ct);
            return null;
        }

        await NotifyResultAsync(result, sourceCode, ct);
        await CheckStalenessAsync(source.Id, ct);
        return result;
    }

    private async Task NotifyResultAsync(ImportRun r, string sourceCode, CancellationToken ct)
    {
        var summary = Summary(r);

        if (r.Status == ImportRunStatus.Succeeded) logger.LogInformation("임포트 성공: {Summary}", summary);
        if (r.Status == ImportRunStatus.Skipped) logger.LogInformation("변경 없음 (같은 파일): run #{Id}", r.Id);

        if (AlertFor(r) is not { } alert) return;
        var body = r.Status switch
        {
            ImportRunStatus.Succeeded => await WithDetailsAsync(summary, r, sourceCode, ct),
            ImportRunStatus.PendingApproval or ImportRunStatus.Rejected => $"{r.Message}\n{summary}",
            _ => $"{r.Status}: {r.Message}\n{summary}",
        };
        await alerts.NotifyAsync(alert.Level, alert.Title, body, ct);
    }

    /// <summary>실행 결과별 알림 등급과 제목. 알리지 않는 결과(변경 없음)는 null.</summary>
    public static (AlertLevel Level, string Title)? AlertFor(ImportRun r) => r.Status switch
    {
        // 메타 컬럼만 바뀐 행은 알리지 않는다 (DATA-23 일일 변경 리포트)
        ImportRunStatus.Succeeded => r.InsertedRows + r.UpdatedRows + r.MissingRows + r.RestoredRows + r.RemovedRows > 0
            ? (AlertLevel.Info, "공중화장실 데이터 갱신")
            : null,
        ImportRunStatus.Skipped => null,
        ImportRunStatus.PendingApproval => (AlertLevel.Warning, "대량 삭제 보류 — 관리자 승인 필요"),
        ImportRunStatus.Rejected => (AlertLevel.Warning, "사전 검증 거부 — 기존 데이터 유지"),
        _ => (AlertLevel.Error, "임포트 실패"),
    };

    /// <summary>마지막 정상 갱신이 없거나 기준보다 오래됐는지 (NFR-14). 기준과 꼭 같으면 아직 아니다.</summary>
    public static bool IsStale(DateTime? lastOk, DateTime now, TimeSpan staleAfter) =>
        lastOk is null || now - lastOk > staleAfter;

    public static string Summary(ImportRun r) =>
        $"run #{r.Id} · 전체 {r.TotalRows:N0} · 신규 {r.InsertedRows:N0} · 변경 {r.UpdatedRows:N0}"
        + (r.MetadataOnlyRows > 0 ? $" (메타만 {r.MetadataOnlyRows:N0} 별도)" : "")
        + $" · 동일 {r.UnchangedRows:N0} · 누락 {r.MissingRows:N0} · 복귀 {r.RestoredRows:N0} · 삭제 {r.RemovedRows:N0}/{r.RemovalCandidates:N0}";

    /// <summary>요약 뒤에 바뀐 항목과 화장실 몇 곳. 내역을 못 읽어도 알림은 보낸다.</summary>
    private async Task<string> WithDetailsAsync(string summary, ImportRun r, string sourceCode, CancellationToken ct)
    {
        try
        {
            var adapter = ImportRunner.AdapterFor(sourceCode);
            var details = await ImportChangeSummary.BuildAsync(db, r.Id, adapter.MetadataHeaders, ct);
            return details.Length == 0 ? summary : summary + "\n" + details;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "변경 내역 요약 실패: run #{Id}", r.Id);
            return summary;
        }
    }

    private async Task<ImportRun> RecordFetchFailureAsync(int sourceId, ImportTrigger trigger, Exception ex, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var run = new ImportRun
        {
            SourceId = sourceId,
            Trigger = trigger,
            Status = ImportRunStatus.Failed,
            FileSha256 = "",
            NormalizerVersion = ImportRunner.NormalizerVersion,
            Message = "다운로드 실패: " + ex.Message,
            StartedAt = now,
            FinishedAt = now,
        };
        db.ImportRuns.Add(run);
        await db.SaveChangesAsync(ct);
        return run;
    }

    private async Task CheckStalenessAsync(int sourceId, CancellationToken ct)
    {
        var last = await ImportRunner.LastAppliedAsync(db, sourceId, ct);
        var lastOk = await db.ImportRuns.AsNoTracking()
            .Where(r => r.SourceId == sourceId && (r.Status == ImportRunStatus.Succeeded || r.Status == ImportRunStatus.Skipped || r.Status == ImportRunStatus.PendingApproval))
            .MaxAsync(r => (DateTime?)r.StartedAt, ct);

        var now = _clock.GetUtcNow().UtcDateTime;
        if (IsStale(lastOk, now, StaleAfter))
        {
            var when = lastOk is null ? "기록 없음" : $"{(now - lastOk.Value).TotalHours:N0}시간 전";
            await alerts.NotifyAsync(AlertLevel.Warning, "공중화장실 데이터가 오래됨",
                $"마지막 정상 갱신: {when} (기준 {StaleAfter.TotalHours:N0}시간). 마지막 반영 run #{last?.Id.ToString() ?? "-"}", ct);
        }
    }
}
