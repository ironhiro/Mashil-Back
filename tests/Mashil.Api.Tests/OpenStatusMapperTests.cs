using Mashil.Api.Endpoints;
using Mashil.Domain;

namespace Mashil.Api.Tests;

public class OpenStatusMapperTests
{
    [Fact]
    public void NowKst_converts_utc_to_kst()
    {
        // 15:00 UTC 부터는 한국 날짜가 하루 앞선다: 판정의 요일과 분이 KST 기준이어야 한다
        Assert.Equal(new DateTime(2026, 11, 14, 23, 59, 0), OpenStatusMapper.ToKst(new DateTime(2026, 11, 14, 14, 59, 0, DateTimeKind.Utc)));
        Assert.Equal(new DateTime(2026, 11, 15, 0, 0, 0), OpenStatusMapper.ToKst(new DateTime(2026, 11, 14, 15, 0, 0, DateTimeKind.Utc)));
        // 해가 바뀌는 순간
        Assert.Equal(new DateTime(2027, 1, 1, 0, 0, 0), OpenStatusMapper.ToKst(new DateTime(2026, 12, 31, 15, 0, 0, DateTimeKind.Utc)));

        var diff = OpenStatusMapper.NowKst() - DateTime.UtcNow.AddHours(9);
        Assert.True(diff.Duration() < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Utc_saturday_afternoon_is_evaluated_as_kst_sunday()
    {
        // 토 22:00~02:00 만 있는 곳. 2026-11-14(토) 16:00 UTC = 11-15(일) 01:00 KST → 토요일 구간이 이어지는 중
        var rows = new List<ScheduleRow> { new(DayType.Sat, 22 * 60, 2 * 60, false), new(DayType.Sun, null, null, true) };
        var nowKst = OpenStatusMapper.ToKst(new DateTime(2026, 11, 14, 16, 0, 0, DateTimeKind.Utc));
        var dto = OpenStatusMapper.Evaluate(ScheduleStatus.Scheduled, rows, nowKst, []);
        Assert.Equal(OpenStatusKind.Open, dto.Kind);
        Assert.Equal("02:00", dto.ClosesAt);
    }

    [Fact]
    public void Closing_at_24_00_is_labelled_midnight()
    {
        var rows = new List<ScheduleRow> { new(DayType.Sat, 6 * 60, 1440, false) };
        var dto = OpenStatusMapper.Evaluate(ScheduleStatus.Scheduled, rows, new DateTime(2026, 11, 14, 23, 59, 0), []);
        Assert.Equal(OpenStatusKind.Open, dto.Kind);
        Assert.Equal("24:00", dto.ClosesAt);
        Assert.Equal("영업중 · 자정까지", dto.Label);
    }
}
