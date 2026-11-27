using OnCall;

namespace OnCall.Tests;

/// <summary>
/// How long a machine has been down, as a person says it: minutes up to two hours, then hours, then days from two days on.
/// Found 2026-11-18 recording the demo: the frozen demo data has stops of 106 days, and the greeting read out "153850분".
/// </summary>
public class PhrasesTests
{
    [Theory]
    [InlineData("ko", 37, "ProvingLine MES입니다. COAT-A1 설비가 멈춘 지 37분 됐습니다. 정지 사유는 고장입니다. 확인 부탁드립니다.")]
    [InlineData("ko", 119, "ProvingLine MES입니다. COAT-A1 설비가 멈춘 지 119분 됐습니다. 정지 사유는 고장입니다. 확인 부탁드립니다.")]
    [InlineData("ko", 300, "ProvingLine MES입니다. COAT-A1 설비가 멈춘 지 5시간 됐습니다. 정지 사유는 고장입니다. 확인 부탁드립니다.")]
    [InlineData("ko", 153850, "ProvingLine MES입니다. COAT-A1 설비가 멈춘 지 106일 됐습니다. 정지 사유는 고장입니다. 확인 부탁드립니다.")]
    [InlineData("en", 1, "This is ProvingLine MES. Equipment COAT-A1 stopped 1 minute ago. The reason is a breakdown. Please check it.")]
    [InlineData("en", 300, "This is ProvingLine MES. Equipment COAT-A1 stopped 5 hours ago. The reason is a breakdown. Please check it.")]
    [InlineData("en", 153850, "This is ProvingLine MES. Equipment COAT-A1 stopped 106 days ago. The reason is a breakdown. Please check it.")]
    [InlineData("hu", 37, "Itt a ProvingLine MES. A(z) COAT-A1 berendezés 37 perce állt le. A leállás oka: meghibásodás. Kérem, nézze meg.")]
    [InlineData("hu", 300, "Itt a ProvingLine MES. A(z) COAT-A1 berendezés 5 órája állt le. A leállás oka: meghibásodás. Kérem, nézze meg.")]
    [InlineData("hu", 153850, "Itt a ProvingLine MES. A(z) COAT-A1 berendezés 106 napja állt le. A leállás oka: meghibásodás. Kérem, nézze meg.")]
    public void Greeting_says_the_stop_in_a_spoken_unit(string lang, int minutes, string expected) =>
        Assert.Equal(expected, Phrases.Greeting(lang, "COAT-A1", Phrases.Breakdown(lang), minutes));

    [Theory]
    [InlineData("ko", 2880, "[ProvingLine MES] COAT-A1 설비가 고장으로 멈췄습니다. 공정 P03 코팅, 멈춘 지 2일입니다. 확인해 주세요.")]
    [InlineData("en", 2879, "[ProvingLine MES] Equipment COAT-A1 has stopped with a breakdown. Operation P03, stopped 47 hours ago. Please acknowledge.")]
    [InlineData("en", 120, "[ProvingLine MES] Equipment COAT-A1 has stopped with a breakdown. Operation P03, stopped 2 hours ago. Please acknowledge.")]
    public void Messenger_text_uses_the_same_units(string lang, int minutes, string expected) =>
        Assert.Equal(expected, Phrases.MessengerText(lang, "COAT-A1", lang == "ko" ? "P03 코팅" : "P03", minutes));
}
