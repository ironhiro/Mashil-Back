using Mashil.Domain;

namespace Mashil.Import.Tests;

/// <summary>
/// 일일 갱신의 알림 분기 (DATA-21, NFR-14). DB 없이 판정만 본다.
/// 실제 실행 흐름(다운로드 실패, 잠금으로 건너뜀 등)은 통합 테스트 DailyImportJobDbTests.
/// </summary>
public class DailyImportAlertTests
{
    private static ImportRun Run(ImportRunStatus status, Action<ImportRun>? set = null)
    {
        var r = new ImportRun { FileSha256 = "abc", NormalizerVersion = ImportRunner.NormalizerVersion, Status = status, TotalRows = 100 };
        set?.Invoke(r);
        return r;
    }

    [Fact]
    public void Failed_import_alerts_as_error()
    {
        Assert.Equal((AlertLevel.Error, "임포트 실패"), DailyImportJob.AlertFor(Run(ImportRunStatus.Failed)));
        // 끝나지 못한 상태도 조용히 넘기지 않는다
        Assert.Equal(AlertLevel.Error, DailyImportJob.AlertFor(Run(ImportRunStatus.Abandoned))!.Value.Level);
        Assert.Equal(AlertLevel.Error, DailyImportJob.AlertFor(Run(ImportRunStatus.Running))!.Value.Level);
    }

    [Fact]
    public void Rejected_by_validation_alerts_as_warning() =>
        Assert.Equal((AlertLevel.Warning, "사전 검증 거부 — 기존 데이터 유지"), DailyImportJob.AlertFor(Run(ImportRunStatus.Rejected)));

    [Fact]
    public void Mass_removal_pending_alerts_as_warning() =>
        Assert.Equal((AlertLevel.Warning, "대량 삭제 보류 — 관리자 승인 필요"),
            DailyImportJob.AlertFor(Run(ImportRunStatus.PendingApproval, r => r.RemovalCandidates = 50)));

    [Fact]
    public void Same_file_skipped_sends_no_alert() =>
        Assert.Null(DailyImportJob.AlertFor(Run(ImportRunStatus.Skipped)));

    [Fact]
    public void Success_without_changes_sends_no_alert()
    {
        Assert.Null(DailyImportJob.AlertFor(Run(ImportRunStatus.Succeeded, r => r.UnchangedRows = 100)));
        // 메타 컬럼만 바뀐 행, 건너뛴 행, 삭제 후보(아직 삭제 전)는 변경으로 치지 않는다
        Assert.Null(DailyImportJob.AlertFor(Run(ImportRunStatus.Succeeded, r =>
        {
            r.MetadataOnlyRows = 30;
            r.SkippedRows = 1;
            r.RemovalCandidates = 2;
            r.NewIssues = 4;
        })));
    }

    public static TheoryData<Action<ImportRun>> Changes => new()
    {
        r => r.InsertedRows = 1,
        r => r.UpdatedRows = 1,
        r => r.MissingRows = 1,
        r => r.RestoredRows = 1,
        r => r.RemovedRows = 1,
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void Success_with_any_change_alerts_as_info(Action<ImportRun> change) =>
        Assert.Equal((AlertLevel.Info, "공중화장실 데이터 갱신"), DailyImportJob.AlertFor(Run(ImportRunStatus.Succeeded, change)));

    private static readonly DateTime Now = new(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Limit = TimeSpan.FromHours(48);

    [Fact]
    public void Stale_when_there_is_no_successful_run() =>
        Assert.True(DailyImportJob.IsStale(null, Now, Limit));

    [Fact]
    public void Stale_only_after_48_hours()
    {
        Assert.False(DailyImportJob.IsStale(Now, Now, Limit));
        Assert.False(DailyImportJob.IsStale(Now.AddHours(-47), Now, Limit));
        Assert.False(DailyImportJob.IsStale(Now.AddHours(-48), Now, Limit)); // 꼭 48시간은 아직
        Assert.True(DailyImportJob.IsStale(Now.AddHours(-48).AddSeconds(-1), Now, Limit));
        Assert.True(DailyImportJob.IsStale(Now.AddDays(-7), Now, Limit));
    }

    [Fact]
    public void Default_staleness_limit_is_48_hours()
    {
        var job = new DailyImportJob(null!, null!, null!, ImportPolicy.Default, null!);
        Assert.Equal(TimeSpan.FromHours(48), job.StaleAfter);
    }

    [Fact]
    public void Summary_lists_counts_and_mentions_metadata_only_rows_separately()
    {
        var r = Run(ImportRunStatus.Succeeded, r =>
        {
            r.Id = 7; r.TotalRows = 1234; r.InsertedRows = 1; r.UpdatedRows = 2; r.UnchangedRows = 3;
            r.MissingRows = 4; r.RestoredRows = 5; r.RemovedRows = 6; r.RemovalCandidates = 8;
        });
        Assert.Equal("run #7 · 전체 1,234 · 신규 1 · 변경 2 · 동일 3 · 누락 4 · 복귀 5 · 삭제 6/8", DailyImportJob.Summary(r));

        r.MetadataOnlyRows = 9;
        Assert.Contains("변경 2 (메타만 9 별도)", DailyImportJob.Summary(r));
    }
}
