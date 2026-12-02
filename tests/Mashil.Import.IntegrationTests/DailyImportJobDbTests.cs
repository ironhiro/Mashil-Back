using System.Net;
using System.Net.Http.Headers;
using Mashil.Domain;
using Mashil.Import.LocalData;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mashil.Import.IntegrationTests;

/// <summary>
/// 일일 갱신 1회의 알림 분기 (DATA-21, NFR-14): 다운로드 실패, 검증 거부, 대량 삭제 보류, 변경 없음, 48시간 신선도, 잠금으로 건너뜀.
/// 등급과 제목의 판정 자체는 DB 없는 단위 테스트 DailyImportAlertTests 에 있다.
/// </summary>
public class DailyImportJobDbTests
{
    private const string Src = DataSourceCodes.LocalDataPublicRestroom;
    private const string StaleTitle = "공중화장실 데이터가 오래됨";

    private static readonly ImportPolicy Loose = ImportPolicy.Default with { MaxRowDropRatio = 1, MaxSizeChangeRatio = 100, MaxRemovalRatio = 1 };
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 19, 30, 0, TimeSpan.Zero);

    private sealed record Alert(AlertLevel Level, string Title, string Body);

    private sealed class RecordingNotifier : IAlertNotifier
    {
        public List<Alert> Sent { get; } = [];
        public Task NotifyAsync(AlertLevel level, string title, string body, CancellationToken ct = default)
        {
            Sent.Add(new Alert(level, title, body));
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>정보 페이지와 빈도 확인은 200, 다운로드는 넘겨받은 파일. 파일이 없으면 오류 페이지(HTML)를 돌려준다.</summary>
    private sealed class FakeLocalData(SourceFile? file) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/file/download/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });

            if (file is null)
            {
                var html = new StringContent("<html><body>error</body></html>");
                html.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = html });
            }

            var content = new ByteArrayContent(file.Bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            content.Headers.ContentLength = file.Bytes.LongLength;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>일일 갱신을 한 번 돌리고 그 회차에 나간 알림을 돌려준다. <paramref name="file"/> 이 null 이면 다운로드 실패.</summary>
    private static async Task<(ImportRun? Run, List<Alert> Alerts)> RunJob(TestDatabase tdb, SourceFile? file, DateTimeOffset now, ImportPolicy? policy = null)
    {
        await using var db = tdb.NewContext();
        var alerts = new RecordingNotifier();
        var fetcher = new LocalDataFileFetcher(new LocalDataFetchOptions(), _ => new FakeLocalData(file), (_, _) => Task.CompletedTask);
        var job = new DailyImportJob(db, fetcher, alerts, policy ?? Loose, NullLogger<DailyImportJob>.Instance, new FixedClock(now));
        var run = await job.ExecuteOnceAsync(Src, ImportTrigger.Scheduled, CancellationToken.None);
        return (run, alerts.Sent);
    }

    [DbFact]
    public async Task Download_failure_alerts_error_and_records_a_failed_run()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await RunJob(tdb, Files.Of("K1", "K2"), T0);

        var (run, alerts) = await RunJob(tdb, null, T0.AddHours(24));

        Assert.Equal(ImportRunStatus.Failed, run!.Status);
        Assert.StartsWith("다운로드 실패", run.Message);
        var alert = Assert.Single(alerts);
        Assert.Equal(AlertLevel.Error, alert.Level);
        Assert.Equal("공중화장실 데이터 다운로드 실패", alert.Title);

        // 기존 데이터는 그대로
        await using var db = tdb.NewContext();
        Assert.Equal(2, await db.Toilets.CountAsync(t => t.Status == ToiletStatus.Active));
    }

    [DbFact]
    public async Task Changes_alert_info_and_same_file_sends_nothing()
    {
        await using var tdb = await TestDatabase.CreateAsync();

        var (first, firstAlerts) = await RunJob(tdb, Files.Of("K1", "K2"), T0);
        Assert.Equal(ImportRunStatus.Succeeded, first!.Status);
        var info = Assert.Single(firstAlerts);
        Assert.Equal(AlertLevel.Info, info.Level);
        Assert.Equal("공중화장실 데이터 갱신", info.Title);
        Assert.Contains("신규 2", info.Body);

        // 다음 날 같은 파일: 변경 없음, 알림 없음
        var (second, secondAlerts) = await RunJob(tdb, Files.Of("K1", "K2"), T0.AddHours(24));
        Assert.Equal(ImportRunStatus.Skipped, second!.Status);
        Assert.Empty(secondAlerts);
    }

    [DbFact]
    public async Task Rejected_file_alerts_warning_and_keeps_data()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await RunJob(tdb, Files.Of("K1", "K2"), T0);

        var broken = new SourceFile("a,b,c\r\n1,2,3\r\n"u8.ToArray(), "broken.csv");
        var (run, alerts) = await RunJob(tdb, broken, T0.AddHours(24));

        Assert.Equal(ImportRunStatus.Rejected, run!.Status);
        var alert = Assert.Single(alerts);
        Assert.Equal(AlertLevel.Warning, alert.Level);
        Assert.Equal("사전 검증 거부 — 기존 데이터 유지", alert.Title);

        await using var db = tdb.NewContext();
        Assert.Equal(2, await db.Toilets.CountAsync(t => t.Status == ToiletStatus.Active));
    }

    [DbFact]
    public async Task Mass_removal_alerts_warning_and_waits_for_approval()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        var policy = Loose with { MaxRemovalRatio = 0.01 };
        await RunJob(tdb, Files.Of("K1", "K2"), T0, policy);

        // K2 가 세 번 연속 빠진다. 같은 파일은 건너뛰므로 회차마다 K1 의 이름을 바꾼다
        await RunJob(tdb, Files.Raw(Files.Row("K1", "첫째")), T0.AddHours(24), policy);
        await RunJob(tdb, Files.Raw(Files.Row("K1", "둘째")), T0.AddHours(48), policy);
        var (run, alerts) = await RunJob(tdb, Files.Raw(Files.Row("K1", "셋째")), T0.AddHours(72), policy);

        Assert.Equal(ImportRunStatus.PendingApproval, run!.Status);
        Assert.Equal(0, run.RemovedRows);
        var alert = Assert.Single(alerts);
        Assert.Equal(AlertLevel.Warning, alert.Level);
        Assert.Equal("대량 삭제 보류 — 관리자 승인 필요", alert.Title);
    }

    [DbFact]
    public async Task Stale_warning_after_48_hours_without_a_successful_run()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await RunJob(tdb, Files.Of("K1", "K2"), T0);

        // 47시간 뒤 실패: 아직 기준 안
        var (_, within) = await RunJob(tdb, null, T0.AddHours(47));
        Assert.DoesNotContain(within, a => a.Title == StaleTitle);

        // 49시간 뒤 실패: 다운로드 실패 알림에 더해 신선도 경고
        var (_, after) = await RunJob(tdb, null, T0.AddHours(49));
        Assert.Equal(2, after.Count);
        Assert.Equal(AlertLevel.Error, after[0].Level);
        var stale = after[1];
        Assert.Equal(AlertLevel.Warning, stale.Level);
        Assert.Equal(StaleTitle, stale.Title);
        Assert.Contains("49시간 전", stale.Body);
    }

    [DbFact]
    public async Task Stale_warning_when_there_is_no_successful_run_at_all()
    {
        await using var tdb = await TestDatabase.CreateAsync();

        var (_, alerts) = await RunJob(tdb, null, T0);

        var stale = Assert.Single(alerts, a => a.Title == StaleTitle);
        Assert.Contains("기록 없음", stale.Body);
    }

    [DbFact]
    public async Task Unchanged_file_counts_as_fresh()
    {
        // 원본이 며칠째 같아도 받아 와서 확인했으면 정상 갱신이다 (DATA-18, NFR-14)
        await using var tdb = await TestDatabase.CreateAsync();
        await RunJob(tdb, Files.Of("K1", "K2"), T0);

        var (run, alerts) = await RunJob(tdb, Files.Of("K1", "K2"), T0.AddHours(72));

        Assert.Equal(ImportRunStatus.Skipped, run!.Status);
        Assert.Empty(alerts);
    }

    [DbFact]
    public async Task Skipped_by_import_lock_still_checks_staleness()
    {
        // QA 2026-12-02: 잠금으로 건너뛴 회차는 신선도를 보지 않아, 잠금이 계속 잡혀 있으면 아무 알림도 없었다
        await using var tdb = await TestDatabase.CreateAsync();
        await RunJob(tdb, Files.Of("K1", "K2"), T0);

        await using var other = tdb.NewContext();
        var sourceId = await other.DataSources.Where(s => s.Code == Src).Select(s => s.Id).SingleAsync();
        await using var held = await ImportLock.TryAcquireAsync(other, sourceId, CancellationToken.None);
        Assert.NotNull(held);

        // 기준 안: 건너뛰고 알림 없음
        var (fresh, freshAlerts) = await RunJob(tdb, Files.Of("K1", "K2", "K3"), T0.AddHours(24));
        Assert.Null(fresh);
        Assert.Empty(freshAlerts);

        // 기준을 넘김: 건너뛰지만 신선도 경고는 나간다
        var (stale, staleAlerts) = await RunJob(tdb, Files.Of("K1", "K2", "K3"), T0.AddHours(49));
        Assert.Null(stale);
        var alert = Assert.Single(staleAlerts);
        Assert.Equal(AlertLevel.Warning, alert.Level);
        Assert.Equal(StaleTitle, alert.Title);

        // 건너뛴 회차는 실행 기록을 남기지 않는다
        await using var db = tdb.NewContext();
        Assert.Equal(1, await db.ImportRuns.CountAsync());
    }
}
