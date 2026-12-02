using Mashil.Api.Endpoints;

namespace Mashil.Api.Tests;

/// <summary>검색어 ILIKE 패턴 (#19). %, _, \ 는 글자 그대로 찾는다 (이스케이프 문자 \).</summary>
public class SearchPatternTests
{
    [Theory]
    [InlineData("화장실", "%화장실%")]
    [InlineData("  시청  ", "%시청%")]
    [InlineData("%", @"%\%%")]
    [InlineData("_", @"%\_%")]
    [InlineData("a_b", @"%a\_b%")]
    [InlineData("100%", @"%100\%%")]
    [InlineData(@"a\b", @"%a\\b%")]
    [InlineData(@"\%", @"%\\\%%")]
    public void Wildcards_and_escape_are_escaped(string q, string pattern) =>
        Assert.Equal(pattern, ToiletEndpoints.ContainsPattern(q));

    // NUL 이 든 검색어는 PostgreSQL 이 거부해 500 이 났다 (QA 2026-12-02)
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("\0", "")]
    [InlineData("a\0b", "ab")]
    [InlineData("\t광화문\r\n", "광화문")]
    [InlineData("  세종 대로  ", "세종 대로")]
    public void Control_characters_and_outer_spaces_are_removed(string? q, string cleaned) =>
        Assert.Equal(cleaned, ToiletEndpoints.CleanQuery(q));

    // 조합형(NFD) 광화문은 0건이었다 (QA 2026-12-02, e-backend-02)
    [Theory]
    [InlineData("광화문", "광화문")]
    [InlineData(" 세종 대로 ", "세종 대로")]
    [InlineData("광화문", "광화문")]
    [InlineData("café", "café")]
    [InlineData("ᄀ\0ᅪᆼ", "광")] // 제어 문자를 뺀 뒤에 모은다
    public void Decomposed_hangul_is_composed(string q, string cleaned) =>
        Assert.Equal(cleaned, ToiletEndpoints.CleanQuery(q));

    [Fact]
    public void Decomposed_query_is_measured_after_composing()
    {
        // 완성형 100자는 조합형으로 200~300자다. 길이 제한은 모은 뒤의 길이로 본다
        var composed = new string('광', ToiletEndpoints.MaxQueryLength);
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
        Assert.True(decomposed.Length > ToiletEndpoints.MaxQueryLength);
        Assert.Equal(composed, ToiletEndpoints.CleanQuery(decomposed));
    }

    [Fact]
    public void Invalid_unicode_does_not_throw()
    {
        var loneSurrogate = "a" + (char)0xD800 + "b";
        Assert.Equal(loneSurrogate, ToiletEndpoints.CleanQuery(loneSurrogate));
    }

    [Fact]
    public void Query_length_limit_fits_real_names_and_addresses() => Assert.Equal(100, ToiletEndpoints.MaxQueryLength);

    [Fact]
    public void Escape_character_is_a_single_backslash() => Assert.Equal(@"\", ToiletEndpoints.LikeEscape);
}
