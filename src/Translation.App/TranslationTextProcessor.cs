using System.Text;
using System.Text.RegularExpressions;

namespace Translation.App;

public sealed record TranslationBlock(int SegmentStart, int SegmentCount)
{
    public bool IsBlank => SegmentCount == 0;
}

public sealed record TranslationPlan(
    string NewLine,
    IReadOnlyList<string> Segments,
    IReadOnlyList<TranslationBlock> Blocks);

/// <summary>
/// 本地句子级翻译的预处理与后处理：
/// 1) 合并 PDF/OCR 造成的句中软换行，同时保留空行、列表项与标题换行；
/// 2) 将长段落按中英文句读切分为独立句子，避免单句过长导致退化或截断；
/// 3) 对无标点超长句按子句切分，与原生核心的 token 切分构成双层保护；
/// 4) 译文按原段落结构拼回并清理中文标点周围多余空格。
/// </summary>
public static partial class TranslationTextProcessor
{
    private const int MaxSegmentChars = 320;
    private const int MaxSegmentWords = 75;
    private const int LongClauseThresholdChars = 220;
    private const int MinChineseMergeLineLength = 10;
    private const int MinEnglishHeadingWords = 4;

    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc",
        "eg", "ie", "e.g", "i.e", "fig", "no", "vol", "pp", "approx",
        "inc", "ltd", "corp", "dept", "est", "al", "u.s", "u.k",
        "jan", "feb", "mar", "apr", "aug", "sep", "sept", "oct", "nov", "dec",
    };

    [GeneratedRegex(@"^(?:[-*+•·▪◦—]\s+|\d{1,3}[.)、]\s+|[（(]\d{1,3}[)）]\s*\S|[①-⑳]\s*\S|[一二三四五六七八九十]+、\s*\S|\[(?:\d{1,3}|x|X| )\]\s+)")]
    private static partial Regex ListMarkerRegex();

    [GeneratedRegex(@"[ \t]+([。，、；：？！）】》」』”’])")]
    private static partial Regex SpaceBeforeChinesePunctRegex();

    [GeneratedRegex(@"([（【《「『“‘])[ \t]+")]
    private static partial Regex SpaceAfterChineseOpenPunctRegex();

    [GeneratedRegex(@"(?<=[\u4E00-\u9FFF\u3400-\u4DBF\uF900-\uFAFF])[ \t]*,[ \t]*")]
    private static partial Regex CommaAfterCjkRegex();

    [GeneratedRegex(@"(?<=[^\d\s])[ \t]*,[ \t]*(?=[\u4E00-\u9FFF\u3400-\u4DBF\uF900-\uFAFF])")]
    private static partial Regex CommaBeforeCjkRegex();

    public static TranslationPlan Prepare(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new TranslationPlan("\n", Array.Empty<string>(), Array.Empty<TranslationBlock>());
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var rawLines = SplitRawLines(text);
        var logicalLines = MergeSoftWrappedLines(rawLines);

        var segments = new List<string>();
        var blocks = new List<TranslationBlock>(logicalLines.Count);

        foreach (var line in logicalLines)
        {
            if (line.Length == 0)
            {
                blocks.Add(new TranslationBlock(segments.Count, 0));
                continue;
            }

            var start = segments.Count;
            SplitParagraphIntoSegments(line, segments);
            blocks.Add(new TranslationBlock(start, segments.Count - start));
        }

        return new TranslationPlan(newline, segments, blocks);
    }

    public static string Assemble(
        TranslationPlan plan,
        IReadOnlyList<string> translatedSegments,
        DetectedLanguage sourceLanguage)
    {
        if (translatedSegments.Count != plan.Segments.Count)
        {
            throw new ArgumentException(
                $"译文片段数量 ({translatedSegments.Count}) 与原文 ({plan.Segments.Count}) 不匹配。",
                nameof(translatedSegments));
        }

        if (plan.Blocks.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>(plan.Blocks.Count);
        foreach (var block in plan.Blocks)
        {
            if (block.IsBlank)
            {
                lines.Add(string.Empty);
                continue;
            }

            var paragraph = JoinTranslatedBlock(
                translatedSegments,
                block.SegmentStart,
                block.SegmentCount,
                sourceLanguage);

            if (sourceLanguage == DetectedLanguage.English)
            {
                paragraph = CleanChineseOutput(paragraph);
            }

            lines.Add(paragraph);
        }

        return string.Join(plan.NewLine, lines);
    }

    public static string CleanChineseOutput(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text.Trim();
        }

        var result = CommaAfterCjkRegex().Replace(text, "，");
        result = CommaBeforeCjkRegex().Replace(result, "，");
        result = SpaceBeforeChinesePunctRegex().Replace(result, "$1");
        result = SpaceAfterChineseOpenPunctRegex().Replace(result, "$1");
        return result.Trim();
    }

    private static List<string> SplitRawLines(string text)
    {
        var lines = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' || c == '\n')
            {
                lines.Add(current.ToString());
                current.Clear();
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
            }
            else
            {
                current.Append(c);
            }
        }

        lines.Add(current.ToString());
        return lines;
    }

    private static List<string> MergeSoftWrappedLines(List<string> rawLines)
    {
        var blocks = new List<string>();
        var currentParagraph = new StringBuilder();
        var lastRawNonBlank = string.Empty;

        foreach (var raw in rawLines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (currentParagraph.Length > 0)
                {
                    blocks.Add(currentParagraph.ToString());
                    currentParagraph.Clear();
                    lastRawNonBlank = string.Empty;
                }

                blocks.Add(string.Empty);
                continue;
            }

            if (currentParagraph.Length == 0)
            {
                currentParagraph.Append(trimmed);
                lastRawNonBlank = trimmed;
                continue;
            }

            if (ShouldMergeLines(lastRawNonBlank, trimmed))
            {
                AppendMergedLine(currentParagraph, lastRawNonBlank, trimmed);
            }
            else
            {
                blocks.Add(currentParagraph.ToString());
                currentParagraph.Clear();
                currentParagraph.Append(trimmed);
            }

            lastRawNonBlank = trimmed;
        }

        if (currentParagraph.Length > 0)
        {
            blocks.Add(currentParagraph.ToString());
        }

        return blocks;
    }

    private static bool ShouldMergeLines(string prev, string next)
    {
        if (prev.Length == 0 || next.Length == 0)
        {
            return false;
        }

        if (ListMarkerRegex().IsMatch(next))
        {
            return false;
        }

        var prevLast = prev[^1];
        if (prevLast is ':' or '：')
        {
            return false;
        }

        if (EndsWithTerminalPunctuation(prev, next))
        {
            return false;
        }

        if (LooksLikeContinuation(prev, next))
        {
            return true;
        }

        // 标题/独立短行保护：无续接线索时，短行视为标题或独立条目，不强制拼接。
        if (ContainsCjk(prev))
        {
            return prev.Length >= MinChineseMergeLineLength;
        }

        if (IsAllCapsAscii(prev))
        {
            return false;
        }

        return CountAsciiWords(prev) > MinEnglishHeadingWords || prev.Length >= 35;
    }

    private static bool LooksLikeContinuation(string prev, string next)
    {
        var first = next[0];
        if (char.IsAsciiLetterLower(first) || first is ',' or '，' or '.' or '。' or ';' or '；' or ')' or '）' or '、')
        {
            return true;
        }

        var last = prev[^1];
        return last is ',' or '，' or '、' or ';' or '；' or '(' or '（' or '[' or '【' or '-' or '—';
    }

    private static bool EndsWithTerminalPunctuation(string prev, string next)
    {
        var end = prev.Length;
        while (end > 0 && IsClosingBracketOrQuote(prev[end - 1]))
        {
            end--;
        }

        if (end == 0)
        {
            return false;
        }

        var ch = prev[end - 1];
        if (ch is '。' or '！' or '？' or '；' or '…' or '!' or '?')
        {
            return true;
        }

        if (ch != '.')
        {
            return false;
        }

        // 小写开头通常表示前一句并未结束（例如缩写或编号被换行截断）。
        if (char.IsAsciiLetterLower(next[0]))
        {
            return false;
        }

        return !IsNonTerminalPeriod(prev, end - 1, next);
    }

    private static void AppendMergedLine(StringBuilder target, string prev, string next)
    {
        var prevEnd = prev[^1];
        var nextStart = next[0];

        // 英文连字符折行（如 state-\nof-the-art / multi-\nline）直接拼合。
        if (prev.Length >= 2 && prevEnd == '-' && char.IsAsciiLetter(prev[^2]) && char.IsAsciiLetter(nextStart))
        {
            target.Append(next);
            return;
        }

        if (IsCjkPunctuation(prevEnd) || IsCjkPunctuation(nextStart))
        {
            target.Append(next);
            return;
        }

        if (IsCjkRune(prevEnd) && IsCjkRune(nextStart))
        {
            target.Append(next);
            return;
        }

        if (prevEnd is '(' or '[' or '/' or '“' or '‘' || nextStart is ')' or ']' or ',' or '.' or ';' or ':' or '!' or '?')
        {
            target.Append(next);
            return;
        }

        target.Append(' ').Append(next);
    }

    private static void SplitParagraphIntoSegments(string paragraph, List<string> output)
    {
        var start = 0;
        var i = 0;
        while (i < paragraph.Length)
        {
            var c = paragraph[i];
            if (IsChineseSentenceStop(c, i - start, paragraph.Length))
            {
                var end = AdvancePastClosing(paragraph, i + 1, includeTerminalRepeat: true);
                AddSentenceWithLengthGuard(paragraph[start..end], output);
                start = SkipWhitespace(paragraph, end);
                i = start;
                continue;
            }

            if (c is '.' or '!' or '?' && TryFindEnglishSentenceEnd(paragraph, start, i, out var englishEnd))
            {
                AddSentenceWithLengthGuard(paragraph[start..englishEnd], output);
                start = SkipWhitespace(paragraph, englishEnd);
                i = start;
                continue;
            }

            i++;
        }

        if (start < paragraph.Length)
        {
            AddSentenceWithLengthGuard(paragraph[start..], output);
        }
    }

    private static bool IsChineseSentenceStop(char c, int currentLength, int totalLength)
        => c is '。' or '！' or '？'
            || (c == '；' && (currentLength >= 80 || totalLength >= 180));

    private static bool TryFindEnglishSentenceEnd(string text, int sentenceStart, int punctIndex, out int end)
    {
        end = AdvancePastClosing(text, punctIndex + 1, includeTerminalRepeat: true);

        // 句末必须到达字符串结尾或紧跟空白，避免拆分 3.14 / v1.2.3 / App.xaml.cs。
        if (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            return false;
        }

        var nextIndex = SkipWhitespace(text, end);
        if (nextIndex < text.Length && char.IsAsciiLetterLower(text[nextIndex]))
        {
            return false;
        }

        if (text[punctIndex] == '.')
        {
            // 保留 "1. Item" 等编号前缀不拆开。
            if (punctIndex > sentenceStart && char.IsAsciiDigit(text[punctIndex - 1]) && end - sentenceStart <= 5)
            {
                return false;
            }

            var nextChar = nextIndex < text.Length ? text[nextIndex] : '\0';
            if (IsNonTerminalPeriod(text, punctIndex, nextChar == '\0' ? string.Empty : nextChar.ToString()))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNonTerminalPeriod(string text, int dotIndex, string nextText)
    {
        // 省略号 "..." 后跟小写或引号内续写时不拆；若后跟空白+大写句首通常已到句末。
        if (dotIndex > 0 && text[dotIndex - 1] == '.')
        {
            return nextText.Length > 0 && !char.IsAsciiLetterUpper(nextText[0]) && !IsCjkRune(nextText[0]);
        }

        var tokenStart = dotIndex;
        while (tokenStart > 0 && (char.IsAsciiLetter(text[tokenStart - 1]) || text[tokenStart - 1] == '.'))
        {
            tokenStart--;
        }

        var token = text[tokenStart..dotIndex];
        if (token.Length == 0)
        {
            return false;
        }

        if (Abbreviations.Contains(token))
        {
            return true;
        }

        // 单个大写字母缩写（如 "J. K. Rowling" / "U. S."）：仅当紧随其后的词也以大写开头且非句末时跳过。
        if (token.Length == 1 && char.IsAsciiLetterUpper(token[0]))
        {
            var isWordStart = tokenStart == 0 || !char.IsAsciiLetterOrDigit(text[tokenStart - 1]);
            if (isWordStart && nextText.Length > 0 && char.IsAsciiLetterUpper(nextText[0]))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddSentenceWithLengthGuard(string rawSegment, List<string> output)
    {
        var segment = rawSegment.Trim();
        if (segment.Length == 0)
        {
            return;
        }

        if (segment.Length <= MaxSegmentChars && CountAsciiWords(segment) <= MaxSegmentWords)
        {
            output.Add(segment);
            return;
        }

        var remaining = segment.AsSpan();
        while (remaining.Length > 0)
        {
            if (remaining.Length <= MaxSegmentChars && CountAsciiWords(remaining) <= MaxSegmentWords)
            {
                var tail = remaining.Trim().ToString();
                if (tail.Length > 0)
                {
                    output.Add(tail);
                }
                break;
            }

            var splitPos = FindSafeClauseSplit(remaining);
            var chunk = remaining[..splitPos].Trim().ToString();
            if (chunk.Length > 0)
            {
                output.Add(chunk);
            }

            remaining = remaining[splitPos..].TrimStart();
        }
    }

    private static int FindSafeClauseSplit(ReadOnlySpan<char> text)
    {
        var hardEnd = Math.Min(text.Length, MaxSegmentChars);
        if (CountAsciiWords(text[..hardEnd]) > MaxSegmentWords)
        {
            hardEnd = FindNthWordEnd(text, MaxSegmentWords);
        }

        var minSearch = Math.Max(1, Math.Min(hardEnd / 2, LongClauseThresholdChars / 2));

        // 1) 优先在分号/冒号/破折号后切分
        for (var i = hardEnd; i > minSearch; i--)
        {
            if (text[i - 1] is ';' or '；' or ':' or '：' or '—')
            {
                return i;
            }
        }

        // 2) 其次在逗号/顿号后切分
        for (var i = hardEnd; i > minSearch; i--)
        {
            if (text[i - 1] is ',' or '，' or '、')
            {
                return i;
            }
        }

        // 3) 再次在空白处切分，避免截断英文单词
        for (var i = hardEnd; i > minSearch; i--)
        {
            if (char.IsWhiteSpace(text[i - 1]))
            {
                return i;
            }
        }

        return hardEnd;
    }

    private static string JoinTranslatedBlock(
        IReadOnlyList<string> translatedSegments,
        int start,
        int count,
        DetectedLanguage sourceLanguage)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            var piece = translatedSegments[start + i].Trim();
            if (piece.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                if (sourceLanguage == DetectedLanguage.Chinese)
                {
                    builder.Append(' ');
                }
                else
                {
                    var prev = builder[^1];
                    var next = piece[0];
                    if (char.IsAsciiLetterOrDigit(prev) && char.IsAsciiLetterOrDigit(next))
                    {
                        builder.Append(' ');
                    }
                }
            }

            builder.Append(piece);
        }

        return builder.ToString();
    }

    private static int AdvancePastClosing(string text, int index, bool includeTerminalRepeat)
    {
        while (index < text.Length)
        {
            var c = text[index];
            if (includeTerminalRepeat && c is '.' or '!' or '?' or '。' or '！' or '？' or '…')
            {
                index++;
                continue;
            }

            if (IsClosingBracketOrQuote(c))
            {
                index++;
                continue;
            }

            break;
        }

        return index;
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static bool IsClosingBracketOrQuote(char c)
        => c is '"' or '\'' or '”' or '’' or ')' or '）' or ']' or '】' or '」' or '』' or '》';

    private static bool IsCjkPunctuation(char c)
        => c is '。' or '，' or '、' or '；' or '：' or '？' or '！' or '…'
            or '（' or '）' or '【' or '】' or '《' or '》' or '「' or '」' or '『' or '』'
            or '“' or '”' or '‘' or '’';

    private static bool IsCjkRune(char c)
        => (c >= '\u4E00' && c <= '\u9FFF')
            || (c >= '\u3400' && c <= '\u4DBF')
            || (c >= '\uF900' && c <= '\uFAFF');

    private static bool ContainsCjk(string text)
    {
        foreach (var c in text)
        {
            if (IsCjkRune(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAllCapsAscii(string text)
    {
        var hasUpper = false;
        foreach (var c in text)
        {
            if (char.IsAsciiLetterLower(c))
            {
                return false;
            }

            if (char.IsAsciiLetterUpper(c))
            {
                hasUpper = true;
            }
        }

        return hasUpper;
    }

    private static int CountAsciiWords(ReadOnlySpan<char> text)
    {
        var words = 0;
        var inWord = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                words++;
            }
        }

        return words;
    }

    private static int FindNthWordEnd(ReadOnlySpan<char> text, int maxWords)
    {
        var words = 0;
        var inWord = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                if (inWord && words >= maxWords)
                {
                    return i;
                }

                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                words++;
            }
        }

        return text.Length;
    }
}
