using OnCall.Calls;

namespace OnCall.Tests;

/// <summary>The guard of spec 6.3 / D1: a spoken answer may only contain numbers and codes that this turn's evidence contains.</summary>
public class GroundingGuardTests
{
    const string Coat = """{"code":"COAT-A1","elapsedSeconds":2220,"waiting":12}""";

    static GuardResult Check(string answer, params string[] evidence) => GroundingGuard.Check(answer, new Evidence(evidence));

    [Fact]
    public void Grounded_numbers_and_codes_pass()
    {
        var r = Check("COAT-A1은 37분째 멈춰 있고 대기 lot은 12개입니다", Coat);
        Assert.True(r.Passed);
        Assert.Empty(r.Ungrounded);
    }

    [Fact]
    public void Invented_number_fails()
    {
        var r = Check("COAT-A1은 37분째 멈춰 있고 대기 lot은 15개입니다", Coat);
        Assert.False(r.Passed);
        Assert.Equal(["15"], r.Ungrounded);
    }

    [Fact]
    public void Invented_code_fails()
    {
        var r = Check("COAT-B2는 멈춰 있습니다", Coat);
        Assert.False(r.Passed);
        Assert.Equal(["COAT-B2"], r.Ungrounded);
    }

    [Fact]
    public void Time_formats_match()
    {
        var evidence = """{"downAt":"02:14"}""";
        Assert.True(Check("2:14", evidence).Passed);
        Assert.True(Check("2시 14분", evidence).Passed);
        Assert.True(Check("02:14", evidence).Passed);
        Assert.False(Check("2:15", evidence).Passed);
    }

    [Fact]
    public void Answer_without_numbers_passes() => Assert.True(Check("현장에서 판단해 주세요", Coat).Passed);

    [Fact]
    public void Hungarian_and_english_digits()
    {
        Assert.True(Check("A COAT-A1 37 perce áll", Coat).Passed);
        Assert.True(Check("COAT-A1 has been down for 37 minutes", Coat).Passed);
    }

    [Fact]
    public void Digits_inside_a_code_are_not_free_numbers()
    {
        // "A1" and "3" belong to the codes; only the code itself has to be grounded.
        var r = Check("COAT-A1은 멈췄고 STK-3과 LOT-DEMO-00001도 확인했습니다", """{"a":"COAT-A1","b":"STK-3","c":"LOT-DEMO-00001"}""");
        Assert.True(r.Passed);
    }

    [Fact]
    public void Particles_and_punctuation_around_codes_and_numbers_are_ignored()
    {
        var r = Check("(COAT-A1), 12개!", Coat);
        Assert.True(r.Passed);
    }

    [Fact]
    public void Percent_and_decimal_comma_match()
    {
        Assert.True(Check("가동률 93%입니다", """{"util":93}""").Passed);
        Assert.True(Check("Az átlag 1,5 óra", """{"avgHours":1.5}""").Passed);
        Assert.False(Check("가동률 94%입니다", """{"util":93}""").Passed);
    }

    [Fact]
    public void Leading_zeros_are_normalised()
    {
        Assert.True(Check("05분", """{"minutes":5}""").Passed);
    }

    [Fact]
    public void Seconds_fields_also_ground_minutes_and_hours()
    {
        Assert.True(Check("1시간", """{"downSeconds":3700}""").Passed);
        Assert.True(Check("61분", """{"elapsed":3700}""").Passed);
        Assert.True(Check("37분", """{"elapsedSeconds":2244}""").Passed);   // 37.4 min
        Assert.True(Check("38분", """{"elapsedSeconds":2244}""").Passed);   // rounds either way
        Assert.False(Check("40분", """{"elapsedSeconds":2244}""").Passed);
    }

    [Fact]
    public void Since_fields_are_absolute_times_not_durations()
    {
        Assert.False(Check("61분", """{"downSince":3700}""").Passed);
    }

    [Fact]
    public void Hours_round_either_way()
    {
        Assert.True(Check("2시간", """{"elapsedSeconds":6840}""").Passed);   // 1.9 h
        Assert.False(Check("4시간", """{"elapsedSeconds":6840}""").Passed);
    }

    [Fact]
    public void Decimal_fraction_keeps_leading_zeros()
    {
        Assert.False(Check("0.5", """{"x":0.05}""").Passed);
        Assert.False(Check("1.5", """{"x":1.05}""").Passed);
        Assert.True(Check("0.05", """{"x":0.05}""").Passed);
    }

    [Fact]
    public void Digits_inside_evidence_codes_do_not_ground_free_numbers()
    {
        Assert.False(Check("3개", """{"a":"STK-3"}""").Passed);
        Assert.False(Check("7개", """{"a":"LOT-DEMO-00007"}""").Passed);
        Assert.True(Check("STK-3", """{"a":"STK-3"}""").Passed);
    }

    [Fact]
    public void Non_seconds_fields_do_not_become_minutes()
    {
        Assert.False(Check("37분", """{"waiting":2220}""").Passed);
    }

    [Fact]
    public void Evidence_from_several_results_is_pooled()
    {
        Assert.True(Check("COAT-A1 12개, NOTCH-C2 4개", Coat, """{"code":"NOTCH-C2","waiting":4}""").Passed);
    }

    [Fact]
    public void No_evidence_means_any_number_fails()
    {
        Assert.False(Check("3개입니다").Passed);
    }

    [Fact]
    public void Non_json_evidence_is_scanned_as_text()
    {
        Assert.True(Check("COAT-A1 12개", "greeting: COAT-A1 stopped, 12 lots waiting").Passed);
    }
}
