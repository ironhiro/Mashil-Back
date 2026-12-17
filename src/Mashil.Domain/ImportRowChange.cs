namespace Mashil.Domain;

/// <summary>
/// 임포트 1회가 화장실 1곳에 남긴 변화 (DATA-23 일일 변경 리포트의 상세).
/// 원본 행은 덮어쓰므로, 무엇이 바뀌었는지는 여기에만 남는다.
/// </summary>
public sealed class ImportRowChange
{
    public long Id { get; set; }

    public long RunId { get; set; }

    /// <summary>소스 내 자연 키 (LOCALDATA: 관리번호).</summary>
    public required string SourceKey { get; set; }

    public long? ToiletId { get; set; }
    public Toilet? Toilet { get; set; }

    public ImportChangeKind Kind { get; set; }

    /// <summary>
    /// <see cref="ImportChangeKind.Updated"/>·<see cref="ImportChangeKind.MetadataOnly"/> 일 때 바뀐 원본 컬럼 (jsonb).
    /// <c>{"개방시간": {"before": "09:00~18:00", "after": "상시"}}</c>. 그 밖의 종류는 null.
    /// </summary>
    public string? ChangesJson { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum ImportChangeKind
{
    /// <summary>원본에 새로 나타남.</summary>
    Inserted = 0,
    /// <summary>내용 컬럼이 바뀜 (이름, 주소, 칸 수, 개방시간 등).</summary>
    Updated = 1,
    /// <summary>데이터기준일자·갱신시점 같은 메타 컬럼만 바뀜.</summary>
    MetadataOnly = 2,
    /// <summary>원본에서 빠져 Active → Missing.</summary>
    Missing = 3,
    /// <summary>다시 나타나 Missing·Removed → Active.</summary>
    Restored = 4,
    /// <summary>연속 누락 기준을 넘어 Removed.</summary>
    Removed = 5,
}
