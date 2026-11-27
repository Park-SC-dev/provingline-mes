using OnCall.Calls;
using Xunit;

namespace OnCall.Tests;

public sealed class NumberWordsTests
{
    [Theory]
    [InlineData("Rögzítettem, hogy tíz perc múlva ott lesz.", "10")]
    [InlineData("A NOTCH-C2 harminchét perce áll.", "37")]
    [InlineData("Tizenkét percen belül ott vagyok.", "12")]
    [InlineData("Huszonegy lot vár.", "21")]
    [InlineData("Hárommal kevesebb.", "3")]
    [InlineData("I will be there in ten minutes.", "10")]
    [InlineData("It has been down for thirty-seven minutes.", "37")]
    [InlineData("Ninety lots are waiting.", "90")]
    public void Number_words_become_digits(string text, string digits) => Assert.Contains(digits, NumberWords.Digits(text));

    [Theory]
    [InlineData("A gép régóta áll.")]
    [InlineData("The machine has been down for a while.")]
    [InlineData("Tizen")] // a bare prefix is no number
    public void No_number_word_no_digits(string text) =>
        Assert.DoesNotContain(NumberWords.Digits(text), d => d is "10" or "20" or "37");
}
