namespace Win10Clean.Core.Scanning;

/// <summary>只支持 * 和 ? 的简单通配符匹配，不依赖平台。写错的模式一律视为不匹配。</summary>
public static class Wildcard
{
    public static bool IsMatch(string pattern, string name)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.IndexOfAny(['[', '\\']) >= 0)
        {
            return false;
        }

        var patternIndex = 0;
        var nameIndex = 0;
        var starIndex = -1;
        var matchIndex = 0;

        while (nameIndex < name.Length)
        {
            if (patternIndex < pattern.Length && IsLiteralMatch(pattern[patternIndex], name[nameIndex]))
            {
                patternIndex++;
                nameIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex;
                matchIndex = nameIndex;
                patternIndex++;
            }
            else if (starIndex >= 0)
            {
                // 上一个 * 多吃一个字符，再往后试。
                patternIndex = starIndex + 1;
                matchIndex++;
                nameIndex = matchIndex;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;

        static bool IsLiteralMatch(char patternChar, char nameChar) =>
            patternChar == '?' || char.ToUpperInvariant(patternChar) == char.ToUpperInvariant(nameChar);
    }
}
