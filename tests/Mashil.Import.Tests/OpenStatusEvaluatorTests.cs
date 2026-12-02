using Mashil.Domain;
using Mashil.Import.Normalization;

namespace Mashil.Import.Tests;

public class OpenStatusEvaluatorTests
{
    private static List<OpeningSchedule> Schedules(string? openHours, string detail) =>
        OpeningHoursParser.Parse(openHours, detail).Entries
            .Select(e => new OpeningSchedule { DayType = e.Day, OpenMinute = e.Open, CloseMinute = e.Close, IsClosed = e.Closed })
            .ToList();

    // 2026-11-14 은 토요일
    private static readonly DateTime SatEvening = new(2026, 11, 14, 20, 40, 0);
    private static readonly DateTime SatMorning = new(2026, 11, 14, 10, 0, 0);
    private static readonly DateTime SunNight = new(2026, 11, 15, 1, 0, 0);

    private const string Olympic = "월-금06:00~22:00 토-일09:00~18:00 공휴일 휴관";

    [Fact]
    public void Open_within_range_reports_closing_time()
    {
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", Olympic), SatMorning);
        Assert.Equal(OpenStatusKind.Open, s.Kind);
        Assert.Equal(18 * 60, s.ClosesAtMinute);
    }

    [Fact]
    public void Closed_after_hours_reports_next_opening_tomorrow()
    {
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", Olympic), SatEvening);
        Assert.Equal(OpenStatusKind.Closed, s.Kind);
        Assert.Equal(new NextOpening(1, DayType.Sun, 9 * 60), s.NextOpen);
    }

    [Fact]
    public void Holiday_rule_applies_when_date_is_holiday()
    {
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", Olympic), SatMorning, d => d == new DateOnly(2026, 11, 14));
        Assert.Equal(OpenStatusKind.Closed, s.Kind);
    }

    [Fact]
    public void Closed_day_is_skipped_when_finding_next_opening()
    {
        // 일요일 폐쇄 → 토요일 밤에는 월요일 08:00 을 알려 줘야 함
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", "08:00-19:00+일요일폐쇄"), SatEvening);
        Assert.Equal(new NextOpening(2, DayType.Mon, 8 * 60), s.NextOpen);
    }

    [Fact]
    public void Overnight_range_is_open_after_midnight()
    {
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", "22:00~02:00"), SunNight);
        Assert.Equal(OpenStatusKind.Open, s.Kind);
        Assert.Equal(120, s.ClosesAtMinute);
    }

    [Fact]
    public void Overnight_from_yesterday_is_open_when_today_has_no_rule()
    {
        // 금·토만 22:00~02:00 → 일요일 01:00 은 토요일 구간이 이어지는 중 (QA 2026-12-02: Unknown 으로 나왔다)
        var schedules = new List<OpeningSchedule>
        {
            new() { DayType = DayType.Fri, OpenMinute = 22 * 60, CloseMinute = 2 * 60 },
            new() { DayType = DayType.Sat, OpenMinute = 22 * 60, CloseMinute = 2 * 60 },
        };
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, schedules, SunNight);
        Assert.Equal(OpenStatusKind.Open, s.Kind);
        Assert.Equal(120, s.ClosesAtMinute);

        // 02:00 에 닫힌 뒤에는 일요일 정보가 없으니 모름
        var after = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, schedules, new DateTime(2026, 11, 15, 2, 0, 0));
        Assert.Equal(OpenStatusKind.Unknown, after.Kind);
    }

    [Fact]
    public void Partial_schedule_is_unknown_on_missing_day()
    {
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", "월,수,금 09:00~18:00"), SatMorning);
        Assert.Equal(OpenStatusKind.Unknown, s.Kind);
    }

    [Fact]
    public void Weekday_only_schedule_is_closed_on_a_weekday_public_holiday()
    {
        // 2026-09-24 (목) 추석 연휴
        var chuseok = new DateTime(2026, 9, 24, 11, 0, 0);
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", "평일 09:00~18:00"), chuseok, d => d == new DateOnly(2026, 9, 24));
        Assert.Equal(OpenStatusKind.Closed, s.Kind);
        // 다음 날도 연휴가 아니라면 (판정은 isHoliday 대로) 금요일 09:00 에 연다
        Assert.Equal(new NextOpening(1, DayType.Fri, 9 * 60), s.NextOpen);
    }

    [Fact]
    public void Weekday_only_schedule_is_closed_on_saturday()
    {
        var s = OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, Schedules("정시", "(평일)09:00~18:00"), SatMorning);
        Assert.Equal(OpenStatusKind.Closed, s.Kind);
    }

    // ── 경계 (QA 2026-12-02, e-backend-06) ──────────────────────────────

    private static readonly DayType[] Week = [DayType.Mon, DayType.Tue, DayType.Wed, DayType.Thu, DayType.Fri, DayType.Sat, DayType.Sun];

    private static OpeningSchedule Range(DayType day, int open, int close) => new() { DayType = day, OpenMinute = open, CloseMinute = close };
    private static OpeningSchedule ClosedOn(DayType day) => new() { DayType = day, IsClosed = true };
    private static List<OpeningSchedule> EveryDay(int open, int close) => Week.Select(d => Range(d, open, close)).ToList();

    private static DateTime Sat(int hour, int minute) => new(2026, 11, 14, hour, minute, 0);
    private static DateTime Sun(int hour, int minute) => new(2026, 11, 15, hour, minute, 0);
    private static DateTime Mon(int hour, int minute) => new(2026, 11, 16, hour, minute, 0);

    private static OpenStatus At(List<OpeningSchedule> schedules, DateTime nowKst, Func<DateOnly, bool>? isHoliday = null) =>
        OpenStatusEvaluator.Evaluate(ScheduleStatus.Scheduled, schedules, nowKst, isHoliday);

    [Fact]
    public void Open_exactly_at_opening_minute()
    {
        var schedules = Schedules("정시", Olympic); // 토 09:00~18:00
        var before = At(schedules, Sat(8, 59));
        Assert.Equal(OpenStatusKind.Closed, before.Kind);
        Assert.Equal(new NextOpening(0, DayType.Sat, 9 * 60), before.NextOpen);

        var at = At(schedules, Sat(9, 0));
        Assert.Equal(OpenStatusKind.Open, at.Kind);
        Assert.Equal(18 * 60, at.ClosesAtMinute);
    }

    [Fact]
    public void Closed_exactly_at_closing_minute()
    {
        var schedules = Schedules("정시", Olympic);
        Assert.Equal(OpenStatusKind.Open, At(schedules, Sat(17, 59)).Kind);

        var at = At(schedules, Sat(18, 0));
        Assert.Equal(OpenStatusKind.Closed, at.Kind);
        Assert.Null(at.ClosesAtMinute);
        Assert.Equal(new NextOpening(1, DayType.Sun, 9 * 60), at.NextOpen);
    }

    [Fact]
    public void Overnight_range_is_open_before_midnight()
    {
        var schedules = EveryDay(22 * 60, 2 * 60);
        // 저녁 구간이 시작하기 전: 어제 구간은 02:00 에 끝났다
        var before = At(schedules, Sat(21, 59));
        Assert.Equal(OpenStatusKind.Closed, before.Kind);
        Assert.Equal(new NextOpening(0, DayType.Sat, 22 * 60), before.NextOpen);

        foreach (var now in new[] { Sat(22, 0), Sat(23, 0) })
        {
            var s = At(schedules, now);
            Assert.Equal(OpenStatusKind.Open, s.Kind);
            Assert.Equal(2 * 60, s.ClosesAtMinute);
        }
    }

    [Fact]
    public void Overnight_range_closes_exactly_at_end()
    {
        var schedules = EveryDay(22 * 60, 2 * 60);
        Assert.Equal(OpenStatusKind.Open, At(schedules, Sun(1, 59)).Kind);

        var at = At(schedules, Sun(2, 0));
        Assert.Equal(OpenStatusKind.Closed, at.Kind);
        Assert.Equal(new NextOpening(0, DayType.Sun, 22 * 60), at.NextOpen);
    }

    [Fact]
    public void Day_rollover_23_59_to_00_00()
    {
        // 자정 넘김: 요일이 바뀌어도 이어진다
        var overnight = EveryDay(22 * 60, 2 * 60);
        foreach (var now in new[] { Sat(23, 59), Sun(0, 0) })
        {
            var s = At(overnight, now);
            Assert.Equal(OpenStatusKind.Open, s.Kind);
            Assert.Equal(2 * 60, s.ClosesAtMinute);
        }

        // 24:00 에 닫는 곳: 23:59 까지 열림, 00:00 에는 새 날의 규칙 (06:00 에 연다)
        var untilMidnight = EveryDay(6 * 60, 1440);
        Assert.Equal(OpenStatusKind.Open, At(untilMidnight, Sat(23, 59)).Kind);
        var after = At(untilMidnight, Sun(0, 0));
        Assert.Equal(OpenStatusKind.Closed, after.Kind);
        Assert.Equal(new NextOpening(0, DayType.Sun, 6 * 60), after.NextOpen);
    }

    [Fact]
    public void Overnight_carries_into_closed_day_and_holiday()
    {
        // 토 22:00~02:00, 일 휴무 → 일요일 01:00 은 토요일 구간이 이어지는 중
        var satOnly = new List<OpeningSchedule> { Range(DayType.Sat, 22 * 60, 2 * 60), ClosedOn(DayType.Sun) };
        var carried = At(satOnly, Sun(1, 0));
        Assert.Equal(OpenStatusKind.Open, carried.Kind);
        Assert.Equal(2 * 60, carried.ClosesAtMinute);

        var ended = At(satOnly, Sun(2, 0));
        Assert.Equal(OpenStatusKind.Closed, ended.Kind);
        Assert.Equal(new NextOpening(6, DayType.Sat, 22 * 60), ended.NextOpen);

        // 매일 22:00~02:00, 공휴일 휴무. 일요일(11-15)이 공휴일
        var withHoliday = EveryDay(22 * 60, 2 * 60);
        withHoliday.Add(ClosedOn(DayType.Holiday));
        Func<DateOnly, bool> isHoliday = d => d == new DateOnly(2026, 11, 15);

        // 공휴일 새벽: 전날(토) 구간이 이어진다
        Assert.Equal(OpenStatusKind.Open, At(withHoliday, Sun(1, 0), isHoliday).Kind);

        // 공휴일 낮: 닫힘, 다음 개방은 내일(월) 22:00
        var holidayNoon = At(withHoliday, Sun(12, 0), isHoliday);
        Assert.Equal(OpenStatusKind.Closed, holidayNoon.Kind);
        Assert.Equal(new NextOpening(1, DayType.Mon, 22 * 60), holidayNoon.NextOpen);

        // 공휴일 다음 날 새벽: 공휴일에는 열지 않았으니 이어질 구간이 없다
        var dayAfter = At(withHoliday, Mon(1, 0), isHoliday);
        Assert.Equal(OpenStatusKind.Closed, dayAfter.Kind);
        Assert.Equal(new NextOpening(0, DayType.Mon, 22 * 60), dayAfter.NextOpen);
    }

    [Fact]
    public void Close_at_24_00()
    {
        // 1440 = 24:00. 자정 넘김(닫는 분 <= 여는 분)으로 읽으면 안 된다
        var fullDay = EveryDay(0, 1440);
        foreach (var now in new[] { Sat(0, 0), Sat(12, 0), Sat(23, 59) })
        {
            var s = At(fullDay, now);
            Assert.Equal(OpenStatusKind.Open, s.Kind);
            Assert.Equal(1440, s.ClosesAtMinute);
        }

        var s2 = At(EveryDay(6 * 60, 1440), Sat(23, 59));
        Assert.Equal(OpenStatusKind.Open, s2.Kind);
        Assert.Equal(1440, s2.ClosesAtMinute);
        Assert.Equal("24:00", OpenStatusEvaluator.FormatMinute(s2.ClosesAtMinute!.Value));
    }

    [Fact]
    public void Lunch_split_reports_next_opening_today()
    {
        var schedules = new List<OpeningSchedule> { Range(DayType.Sat, 9 * 60, 12 * 60), Range(DayType.Sat, 13 * 60, 18 * 60), ClosedOn(DayType.Sun) };

        var morning = At(schedules, Sat(11, 59));
        Assert.Equal(OpenStatusKind.Open, morning.Kind);
        Assert.Equal(12 * 60, morning.ClosesAtMinute);

        foreach (var now in new[] { Sat(12, 0), Sat(12, 30), Sat(12, 59) })
        {
            var lunch = At(schedules, now);
            Assert.Equal(OpenStatusKind.Closed, lunch.Kind);
            Assert.Equal(new NextOpening(0, DayType.Sat, 13 * 60), lunch.NextOpen);
        }

        var afternoon = At(schedules, Sat(13, 0));
        Assert.Equal(OpenStatusKind.Open, afternoon.Kind);
        Assert.Equal(18 * 60, afternoon.ClosesAtMinute);
    }

    [Fact]
    public void Next_opening_seven_days_later()
    {
        // 토요일만 열고 나머지 요일은 휴무 → 토요일에 닫힌 뒤에는 다음 주 토요일
        var schedules = Week.Where(d => d != DayType.Sat).Select(ClosedOn).ToList();
        schedules.Add(Range(DayType.Sat, 9 * 60, 18 * 60));

        var s = At(schedules, Sat(19, 0));
        Assert.Equal(OpenStatusKind.Closed, s.Kind);
        Assert.Equal(new NextOpening(7, DayType.Sat, 9 * 60), s.NextOpen);

        // 모든 요일이 휴무면 다음 개방이 없다
        var never = At(Week.Select(ClosedOn).ToList(), Sat(19, 0));
        Assert.Equal(OpenStatusKind.Closed, never.Kind);
        Assert.Null(never.NextOpen);
    }

    [Theory]
    [InlineData(ScheduleStatus.AlwaysOpen, OpenStatusKind.AlwaysOpen)]
    [InlineData(ScheduleStatus.NotOpen, OpenStatusKind.Unknown)]
    [InlineData(ScheduleStatus.Irregular, OpenStatusKind.Unknown)]
    [InlineData(ScheduleStatus.FollowsFacility, OpenStatusKind.Unknown)]
    [InlineData(ScheduleStatus.Unknown, OpenStatusKind.Unknown)]
    public void Non_scheduled_statuses(ScheduleStatus status, OpenStatusKind expected) =>
        Assert.Equal(expected, OpenStatusEvaluator.Evaluate(status, [], SatMorning).Kind);
}
