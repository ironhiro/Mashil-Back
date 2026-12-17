using Mashil.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mashil.Import.IntegrationTests;

public class ImportRunnerDbTests
{
    private const string Src = DataSourceCodes.LocalDataPublicRestroom;

    /// <summary>행 수가 크게 줄어드는 시나리오를 위해 비교 검증을 끈 정책.</summary>
    private static readonly ImportPolicy Loose = ImportPolicy.Default with { MaxRowDropRatio = 1, MaxSizeChangeRatio = 100, MaxRemovalRatio = 1 };

    private static async Task<ImportRun> Run(TestDatabase tdb, SourceFile file, ImportPolicy? policy = null, bool force = false)
    {
        await using var db = tdb.NewContext();
        return await new ImportRunner(db, policy).RunAsync(Src, file, ImportTrigger.Manual, new ImportOptions { Force = force });
    }

    private static async Task<ToiletStatus> StatusOf(TestDatabase tdb, string key)
    {
        await using var db = tdb.NewContext();
        return await db.Toilets.Where(t => t.ManagementNo == key).Select(t => t.Status).SingleAsync();
    }

    [DbFact]
    public async Task Missing_row_is_marked_then_restored_when_it_returns()
    {
        await using var tdb = await TestDatabase.CreateAsync();

        var r1 = await Run(tdb, Files.Of("K1", "K2"), Loose);
        Assert.Equal(ImportRunStatus.Succeeded, r1.Status);
        Assert.Equal(2, r1.InsertedRows);

        var r2 = await Run(tdb, Files.Of("K1"), Loose);
        Assert.Equal(1, r2.MissingRows);
        Assert.Equal(ToiletStatus.Missing, await StatusOf(tdb, "K2"));
        Assert.Equal(ToiletStatus.Active, await StatusOf(tdb, "K1"));

        // 같은 내용으로 돌아와도(원본 해시 동일) 복귀해야 한다
        var r3 = await Run(tdb, Files.Of("K1", "K2"), Loose);
        Assert.Equal(1, r3.RestoredRows);
        Assert.Equal(2, r3.UnchangedRows);
        Assert.Equal(ToiletStatus.Active, await StatusOf(tdb, "K2"));
    }

    [DbFact]
    public async Task Removed_after_three_consecutive_misses()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2"), Loose);

        var b = Files.Of("K1");
        await Run(tdb, b, Loose);
        await Run(tdb, b, Loose, force: true);
        Assert.Equal(ToiletStatus.Missing, await StatusOf(tdb, "K2"));

        var r = await Run(tdb, b, Loose, force: true);
        Assert.Equal(1, r.RemovalCandidates);
        Assert.Equal(1, r.RemovedRows);
        Assert.Equal(ToiletStatus.Removed, await StatusOf(tdb, "K2"));
    }

    private static async Task RemoveK2(TestDatabase tdb)
    {
        await Run(tdb, Files.Of("K1", "K2"), Loose);
        for (var i = 0; i < 3; i++) await Run(tdb, Files.Of("K1"), Loose, force: true);
        Assert.Equal(ToiletStatus.Removed, await StatusOf(tdb, "K2"));
    }

    [DbFact]
    public async Task Removed_row_is_restored_when_the_source_lists_it_again()
    {
        // 2026-12-17 운영: 이천시 206곳이 삭제된 다음 날 원본에 돌아왔는데 앱에는 계속 0곳이었다
        await using var tdb = await TestDatabase.CreateAsync();
        await RemoveK2(tdb);

        var back = await Run(tdb, Files.Of("K1", "K2"), Loose);

        Assert.Equal(1, back.RestoredRows);
        Assert.Equal(ToiletStatus.Active, await StatusOf(tdb, "K2"));
        await using var db = tdb.NewContext();
        Assert.Equal(1, await db.ImportRowChanges.CountAsync(c => c.RunId == back.Id && c.SourceKey == "K2" && c.Kind == ImportChangeKind.Restored));
    }

    [DbFact]
    public async Task Already_listed_but_still_removed_row_is_restored_by_the_next_run()
    {
        // 이 수정 전에 원본으로 돌아온 행(이천시)도 다음 실행에서 되살아나야 한다: DB 를 따로 고치지 않는다
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2"), Loose);
        await using (var db = tdb.NewContext())
            await db.Toilets.Where(t => t.ManagementNo == "K2").ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, ToiletStatus.Removed));

        var next = await Run(tdb, Files.Of("K1", "K2", "K3"), Loose);

        Assert.Equal(1, next.RestoredRows);
        Assert.Equal(ToiletStatus.Active, await StatusOf(tdb, "K2"));
    }

    [DbFact]
    public async Task Row_removed_by_an_admin_stays_removed_when_the_source_lists_it()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2"), Loose);
        await using (var db = tdb.NewContext())
        {
            var t = await db.Toilets.SingleAsync(x => x.ManagementNo == "K2");
            t.Status = ToiletStatus.Removed;
            db.ToiletOverrides.Add(new ToiletOverride
            {
                ToiletId = t.Id, FieldName = OverrideFields.Status, ValueJson = "\"Removed\"",
                Source = OverrideSource.Admin, Priority = (int)OverrideSource.Admin,
            });
            await db.SaveChangesAsync();
        }

        var r = await Run(tdb, Files.Of("K1", "K2", "K3"), Loose);

        Assert.Equal(0, r.RestoredRows);
        Assert.Equal(ToiletStatus.Removed, await StatusOf(tdb, "K2"));
    }

    /// <summary>지자체 A(3000000) 20곳 + B(4070000) <paramref name="ofB"/>곳.</summary>
    private static SourceFile TwoRegions(int ofB) => Files.Raw([
        .. Enumerable.Range(1, 20).Select(i => Files.Row($"A{i}")),
        .. Enumerable.Range(1, ofB).Select(i => Files.Row($"B{i}", localGovCode: "4070000")),
    ]);

    [DbTheory]
    [InlineData(20, 9, 11, true)]   // 절반 넘게 빠짐
    [InlineData(20, 10, 10, false)] // 꼭 절반은 보류하지 않음
    [InlineData(10, 0, 10, true)]   // 통째로, 꼭 10곳
    [InlineData(9, 0, 9, false)]    // 통째로 빠져도 10곳 미만
    public async Task Removal_of_most_of_one_region_waits_for_approval(int before, int after, int candidates, bool held)
    {
        // 2026-12-16 운영: 이천시 206곳이 전체의 1% 기준보다 적어 승인 없이 삭제됐다
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, TwoRegions(before), Loose);
        await Run(tdb, TwoRegions(after), Loose);
        await Run(tdb, TwoRegions(after), Loose, force: true);

        var r = await Run(tdb, TwoRegions(after), Loose, force: true);

        Assert.Equal(candidates, r.RemovalCandidates);
        Assert.Equal(held ? ImportRunStatus.PendingApproval : ImportRunStatus.Succeeded, r.Status);
        Assert.Equal(held ? 0 : candidates, r.RemovedRows);
        if (held) Assert.Contains($"4070000 {candidates}/{before}", r.Message);
    }

    [DbFact]
    public async Task Earlier_removals_do_not_count_toward_the_region_total()
    {
        // 이미 삭제된 곳을 분모에 넣으면 남은 곳이 통째로 빠져도 절반이 안 돼 보류되지 않는다
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, TwoRegions(30), Loose);
        await using (var db = tdb.NewContext())
            await db.Toilets.Where(t => t.LocalGovCode == 4070000).OrderBy(t => t.Id).Skip(10)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, ToiletStatus.Removed));
        for (var i = 0; i < 2; i++) await Run(tdb, TwoRegions(0), Loose, force: true);

        var r = await Run(tdb, TwoRegions(0), Loose, force: true);

        Assert.Equal(ImportRunStatus.PendingApproval, r.Status);
        Assert.Contains("4070000 10/10", r.Message);
    }

    [DbFact]
    public async Task Same_file_is_skipped_and_does_not_count_as_a_miss()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2"), Loose);
        var b = Files.Of("K1");
        await Run(tdb, b, Loose);

        var skipped = await Run(tdb, b, Loose);
        Assert.Equal(ImportRunStatus.Skipped, skipped.Status);

        await using var db = tdb.NewContext();
        Assert.Equal(1, await db.RawToiletRecords.Where(r => r.SourceKey == "K2").Select(r => r.ConsecutiveMissing).SingleAsync());
    }

    [DbFact]
    public async Task Mass_removal_waits_for_approval()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        var policy = Loose with { MaxRemovalRatio = 0.01 };
        await Run(tdb, Files.Of("K1", "K2"), policy);
        var b = Files.Of("K1");
        await Run(tdb, b, policy);
        await Run(tdb, b, policy, force: true);

        var pending = await Run(tdb, b, policy, force: true);
        Assert.Equal(ImportRunStatus.PendingApproval, pending.Status);
        Assert.Equal(1, pending.RemovalCandidates);
        Assert.Equal(0, pending.RemovedRows);
        Assert.Equal(ToiletStatus.Missing, await StatusOf(tdb, "K2"));

        await using (var db = tdb.NewContext())
            Assert.Equal(1, await MissingRecordProcessor.ApprovePendingRemovalsAsync(db, pending.Id, policy, CancellationToken.None));
        Assert.Equal(ToiletStatus.Removed, await StatusOf(tdb, "K2"));

        await using var check = tdb.NewContext();
        Assert.Equal(ImportRunStatus.Succeeded, (await check.ImportRuns.SingleAsync(r => r.Id == pending.Id)).Status);
    }

    [DbFact]
    public async Task Legacy_rows_without_source_become_missing_but_never_removed()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await using (var db = tdb.NewContext())
        {
            db.Toilets.Add(new Toilet { ManagementNo = "LEGACY-1", Kind = "공중화장실", Name = "예전 데이터" });
            await db.SaveChangesAsync();
        }

        var a = Files.Of("K1");
        var first = await Run(tdb, a, Loose);
        Assert.Equal(1, first.MissingRows);
        for (var i = 0; i < 4; i++) await Run(tdb, a, Loose, force: true);

        Assert.Equal(ToiletStatus.Missing, await StatusOf(tdb, "LEGACY-1"));
    }

    [DbFact]
    public async Task Status_override_is_not_touched_by_missing_processing()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2"), Loose);
        await using (var db = tdb.NewContext())
        {
            var id = await db.Toilets.Where(t => t.ManagementNo == "K2").Select(t => t.Id).SingleAsync();
            db.ToiletOverrides.Add(new ToiletOverride
            {
                ToiletId = id, FieldName = OverrideFields.Status, ValueJson = "\"Active\"",
                Source = OverrideSource.Admin, Priority = (int)OverrideSource.Admin,
            });
            await db.SaveChangesAsync();
        }

        var b = Files.Of("K1");
        await Run(tdb, b, Loose);
        await Run(tdb, b, Loose, force: true);
        await Run(tdb, b, Loose, force: true);

        Assert.Equal(ToiletStatus.Active, await StatusOf(tdb, "K2"));
    }

    [DbFact]
    public async Task Rejected_file_leaves_data_untouched()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        var keys = Enumerable.Range(1, 20).Select(i => $"K{i}").ToArray();
        await Run(tdb, Files.Of(keys));

        var r = await Run(tdb, Files.Of("K1")); // 기본 정책: 행 수 95% 감소 → 거부
        Assert.Equal(ImportRunStatus.Rejected, r.Status);

        await using var db = tdb.NewContext();
        Assert.Equal(20, await db.Toilets.CountAsync(t => t.Status == ToiletStatus.Active));
        Assert.Equal(0, await db.RawToiletRecords.SumAsync(x => x.ConsecutiveMissing));
    }

    [DbFact]
    public async Task Renormalize_run_is_not_the_prevalidation_baseline()
    {
        // #13: 재정규화(파일 없음, 1행)가 최신 성공 실행이어도 작은 파일은 직전 파일 임포트 기준으로 거부
        await using var tdb = await TestDatabase.CreateAsync();
        var keys = Enumerable.Range(1, 20).Select(i => $"K{i}").ToArray();
        await Run(tdb, Files.Of(keys));

        await using (var db = tdb.NewContext())
        {
            var id = await db.Toilets.Where(t => t.ManagementNo == "K1").Select(t => t.Id).SingleAsync();
            var renorm = await new ImportRunner(db).RenormalizeAsync(Src, toiletIds: [id]);
            Assert.Equal(ImportRunStatus.Succeeded, renorm.Status);
        }

        var r = await Run(tdb, Files.Of("K1", "K2", "K3"));
        Assert.Equal(ImportRunStatus.Rejected, r.Status);

        await using var check = tdb.NewContext();
        Assert.Equal(20, await check.Toilets.CountAsync(t => t.Status == ToiletStatus.Active));

        // 같은 원본을 다시 올리면 재정규화 실행이 끼어 있어도 직전 파일과 같아 건너뜀
        var same = await Run(tdb, Files.Of(keys));
        Assert.Equal(ImportRunStatus.Skipped, same.Status);
    }

    [DbFact]
    public async Task Concurrent_run_is_refused_by_advisory_lock()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await using var holder = tdb.NewContext();
        var source = await holder.DataSources.SingleAsync(s => s.Code == Src);
        await using var held = await ImportLock.TryAcquireAsync(holder, source.Id, CancellationToken.None);
        Assert.NotNull(held);

        await Assert.ThrowsAsync<ImportBusyException>(() => Run(tdb, Files.Of("K1")));
    }

    [DbFact]
    public async Task Stale_running_run_is_marked_abandoned()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        long staleId;
        await using (var db = tdb.NewContext())
        {
            var source = await db.DataSources.SingleAsync(s => s.Code == Src);
            var stale = new ImportRun
            {
                SourceId = source.Id, FileSha256 = "dead", NormalizerVersion = "0",
                Status = ImportRunStatus.Running, StartedAt = DateTime.UtcNow.AddHours(-3), HeartbeatAt = DateTime.UtcNow.AddHours(-3),
            };
            db.ImportRuns.Add(stale);
            await db.SaveChangesAsync();
            staleId = stale.Id;
        }

        var r = await Run(tdb, Files.Of("K1"));
        Assert.Equal(ImportRunStatus.Succeeded, r.Status);

        await using var check = tdb.NewContext();
        Assert.Equal(ImportRunStatus.Abandoned, (await check.ImportRuns.SingleAsync(x => x.Id == staleId)).Status);
    }
}
