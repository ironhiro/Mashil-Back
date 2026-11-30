using Mashil.Domain;
using Microsoft.EntityFrameworkCore;

namespace Mashil.Import.IntegrationTests;

public class ImportChangeLogDbTests
{
    private const string Src = DataSourceCodes.LocalDataPublicRestroom;
    private static readonly ImportPolicy Loose = ImportPolicy.Default with { MaxRowDropRatio = 1, MaxSizeChangeRatio = 100, MaxRemovalRatio = 1 };

    private static async Task<ImportRun> Run(TestDatabase tdb, SourceFile file, bool force = false)
    {
        await using var db = tdb.NewContext();
        return await new ImportRunner(db, Loose).RunAsync(Src, file, ImportTrigger.Manual, new ImportOptions { Force = force });
    }

    private static async Task<List<ImportRowChange>> ChangesOf(TestDatabase tdb, long runId)
    {
        await using var db = tdb.NewContext();
        return await db.ImportRowChanges.AsNoTracking().Where(c => c.RunId == runId).OrderBy(c => c.Id).ToListAsync();
    }

    /// <summary>메타 컬럼(데이터갱신시점)만 바꾼 행.</summary>
    private static string MetaBumped(string key) => Files.Row(key).Replace("2026-11-11 10:00:00", "2026-11-29 10:00:00");

    [DbFact]
    public async Task Content_and_metadata_changes_are_logged_and_counted_apart()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        var first = await Run(tdb, Files.Of("K1", "K2", "K3"));
        Assert.Equal(3, (await ChangesOf(tdb, first.Id)).Count(c => c.Kind == ImportChangeKind.Inserted));

        var r = await Run(tdb, Files.Raw(Files.Row("K1", openHours: "09:00~18:00"), MetaBumped("K2"), Files.Row("K3"), Files.Row("K4")));

        Assert.Equal(ImportRunStatus.Succeeded, r.Status);
        Assert.Equal(1, r.InsertedRows);
        Assert.Equal(1, r.UpdatedRows);
        Assert.Equal(1, r.MetadataOnlyRows);
        Assert.Equal(1, r.UnchangedRows);

        var changes = await ChangesOf(tdb, r.Id);
        var updated = Assert.Single(changes, c => c.Kind == ImportChangeKind.Updated);
        Assert.Equal("K1", updated.SourceKey);
        Assert.NotNull(updated.ToiletId);
        var diff = RowDiff.FromJson(updated.ChangesJson);
        Assert.Equal(["개방시간"], diff.Keys);
        Assert.Equal(new RowDiff.Change("상시", "09:00~18:00"), diff["개방시간"]);

        var meta = Assert.Single(changes, c => c.Kind == ImportChangeKind.MetadataOnly);
        Assert.Equal("K2", meta.SourceKey);
        Assert.Equal(["데이터갱신시점"], RowDiff.FromJson(meta.ChangesJson).Keys);

        Assert.Equal("K4", Assert.Single(changes, c => c.Kind == ImportChangeKind.Inserted).SourceKey);
        Assert.DoesNotContain(changes, c => c.SourceKey == "K3");

        // 메타만 바뀐 행도 화장실에는 반영된다 (출처 정보에 쓰임)
        await using var db = tdb.NewContext();
        var k2 = await db.Toilets.SingleAsync(t => t.ManagementNo == "K2");
        Assert.Equal(new DateTime(2026, 11, 29, 1, 0, 0, DateTimeKind.Utc), k2.DataUpdatedAt);
    }

    [DbFact]
    public async Task Missing_restored_and_removed_are_logged()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2", "K3"));

        var miss = await Run(tdb, Files.Of("K1", "K3"));
        Assert.Equal("K2", Assert.Single(await ChangesOf(tdb, miss.Id), c => c.Kind == ImportChangeKind.Missing).SourceKey);

        var back = await Run(tdb, Files.Of("K1", "K2"));
        var backChanges = await ChangesOf(tdb, back.Id);
        Assert.Equal("K2", Assert.Single(backChanges, c => c.Kind == ImportChangeKind.Restored).SourceKey);
        Assert.Equal("K3", Assert.Single(backChanges, c => c.Kind == ImportChangeKind.Missing).SourceKey);

        var b = Files.Of("K1", "K2");
        await Run(tdb, b, force: true);
        var removed = await Run(tdb, b, force: true);
        Assert.Equal(1, removed.RemovedRows);
        Assert.Equal("K3", Assert.Single(await ChangesOf(tdb, removed.Id), c => c.Kind == ImportChangeKind.Removed).SourceKey);
    }

    [DbFact]
    public async Task Failure_after_missing_processing_rolls_it_back()
    {
        // 2026-11-21·26 운영: 중복 숨김이 실패했는데 누락·삭제는 이미 반영돼 있었다
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2"));

        await using (var db = tdb.NewContext())
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION fail_dup() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'dup marker failed'; END $$;
                CREATE TRIGGER fail_dup BEFORE UPDATE OF "DuplicateOfId" ON toilets FOR EACH ROW EXECUTE FUNCTION fail_dup();
                """);

        // K2 가 빠지고, 같은 화장실이 관리번호만 다르게 두 번 → 중복 숨김이 행을 갱신하다 실패
        var r = await Run(tdb, Files.Raw(Files.Row("K1"), Files.Row("D1", name: "중복"), Files.Row("D2", name: "중복")));
        Assert.Equal(ImportRunStatus.Failed, r.Status);
        Assert.Contains("dup marker failed", r.Message);
        Assert.Equal(0, r.MissingRows);

        await using var check = tdb.NewContext();
        Assert.Equal(ToiletStatus.Active, await check.Toilets.Where(t => t.ManagementNo == "K2").Select(t => t.Status).SingleAsync());
        Assert.Equal(0, await check.RawToiletRecords.Where(x => x.SourceKey == "K2").Select(x => x.ConsecutiveMissing).SingleAsync());
        Assert.DoesNotContain(await ChangesOf(tdb, r.Id), c => c.Kind == ImportChangeKind.Missing);
        // 배치로 커밋한 신규 행은 남는다 (다음 실행이 같은 해시로 건너뜀)
        Assert.Equal(2, (await ChangesOf(tdb, r.Id)).Count(c => c.Kind == ImportChangeKind.Inserted));
    }

    [DbFact]
    public async Task Summary_lists_fields_and_places()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await Run(tdb, Files.Of("K1", "K2"));
        var r = await Run(tdb, Files.Raw(Files.Row("K1", name: "새 이름", openHours: "09:00~18:00"), MetaBumped("K2"), Files.Row("K3")));

        await using var db = tdb.NewContext();
        var text = await ImportChangeSummary.BuildAsync(db, r.Id, ImportRunner.AdapterFor(Src).MetadataHeaders, CancellationToken.None);

        Assert.Contains("바뀐 항목: 개방시간 1 · 화장실명 1", text);
        Assert.Contains("· 새 이름 (K1): 개방시간 '상시' → '09:00~18:00', 화장실명 '테스트 화장실' → '새 이름'", text);
        Assert.Contains("신규\n· 테스트 화장실 (K3)", text);
        Assert.DoesNotContain("K2", text); // 메타만 바뀐 행은 알림에 넣지 않음
    }
}
