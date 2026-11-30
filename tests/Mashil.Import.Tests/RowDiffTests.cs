using Mashil.Domain;
using Mashil.Import.LocalData;

namespace Mashil.Import.Tests;

public class RowDiffTests
{
    private static readonly IReadOnlySet<string> Meta = new LocalDataPublicRestroomAdapter().MetadataHeaders;

    [Fact]
    public void Only_changed_columns_are_listed()
    {
        var before = new Dictionary<string, string?> { ["화장실명"] = "A", ["개방시간"] = "09:00~18:00", ["전화번호"] = null };
        var after = new Dictionary<string, string?> { ["화장실명"] = "A", ["개방시간"] = "상시", ["전화번호"] = null };

        var diff = RowDiff.Compare(before, after);

        var only = Assert.Single(diff);
        Assert.Equal("개방시간", only.Key);
        Assert.Equal(new RowDiff.Change("09:00~18:00", "상시"), only.Value);
        Assert.Equal(ImportChangeKind.Updated, RowDiff.KindOf(diff, Meta));
    }

    [Fact]
    public void Metadata_only_change_is_its_own_kind()
    {
        var before = new Dictionary<string, string?> { ["화장실명"] = "A", ["데이터갱신시점"] = "2026-11-11 10:00:00", ["최종수정시점"] = "x" };
        var after = new Dictionary<string, string?> { ["화장실명"] = "A", ["데이터갱신시점"] = "2026-11-29 10:00:00", ["최종수정시점"] = "y" };

        Assert.Equal(ImportChangeKind.MetadataOnly, RowDiff.KindOf(RowDiff.Compare(before, after), Meta));
    }

    [Fact]
    public void Mixed_change_counts_as_content_change()
    {
        var before = new Dictionary<string, string?> { ["화장실명"] = "A", ["데이터기준일자"] = "2026-11-10" };
        var after = new Dictionary<string, string?> { ["화장실명"] = "B", ["데이터기준일자"] = "2026-11-29" };

        Assert.Equal(ImportChangeKind.Updated, RowDiff.KindOf(RowDiff.Compare(before, after), Meta));
    }

    [Fact]
    public void Added_and_dropped_columns_are_changes()
    {
        var diff = RowDiff.Compare(
            new Dictionary<string, string?> { ["옛컬럼"] = "1" },
            new Dictionary<string, string?> { ["새컬럼"] = "2" });

        Assert.Equal(new RowDiff.Change("1", null), diff["옛컬럼"]);
        Assert.Equal(new RowDiff.Change(null, "2"), diff["새컬럼"]);
    }

    [Fact]
    public void Json_round_trip_keeps_korean_and_nulls()
    {
        var diff = RowDiff.Compare(
            new Dictionary<string, string?> { ["개방시간"] = "09:00~18:00", ["전화번호"] = "02" },
            new Dictionary<string, string?> { ["개방시간"] = "상시", ["전화번호"] = null });

        var json = RowDiff.ToJson(diff);
        Assert.Contains("상시", json); // 유니코드 이스케이프 없이 저장
        Assert.Equal(diff, RowDiff.FromJson(json));
    }
}
