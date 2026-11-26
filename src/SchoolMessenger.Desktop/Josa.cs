namespace SchoolMessenger.Desktop;

// Korean particles chosen by the last sound of the word before them, so a message reads "1교시를", not "1교시을(를)".
// The Mac program keeps a copy in src/SchoolMessenger.Mac/Windows; change both together.
static class Josa
{
    // True when the word ends in a final consonant, null when it cannot be told (a Latin letter, say).
    static bool? Final(string word)
    {
        for (var i = word.Length - 1; i >= 0; i--)
        {
            var c = word[i];
            if (c is >= '가' and <= '힣') return (c - 0xAC00) % 28 != 0;
            // 영 일 이 삼 사 오 육 칠 팔 구
            if (c is >= '0' and <= '9') return "013678".Contains(c);
            if (c is ')' or ']' or '’' or '\'' or '"' or '”' or ' ' or '.') continue;
            return null;
        }
        return null;
    }

    static string Pick(string word, string withFinal, string without) =>
        Final(word) switch { true => withFinal, false => without, null => withFinal + "(" + without + ")" };

    public static string Eul(string word) => Pick(word, "을", "를");
    public static string Eun(string word) => Pick(word, "은", "는");
}
