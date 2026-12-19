using Translation.App;
using Xunit;

namespace Translation.App.Tests;

public sealed class TranslationTextProcessorTests
{
    [Fact]
    public void Prepare_空文本返回空计划()
    {
        var plan = TranslationTextProcessor.Prepare("   \r\n  ");
        Assert.Empty(plan.Segments);
        Assert.Empty(plan.Blocks);
    }

    [Fact]
    public void Prepare_合并英文OCR软换行()
    {
        var input = "Press the hotkey to open the\ntranslation window at any time\nwhen you need to inspect\na memory leak in the process.";
        var plan = TranslationTextProcessor.Prepare(input);

        Assert.Single(plan.Segments);
        Assert.Equal(
            "Press the hotkey to open the translation window at any time when you need to inspect a memory leak in the process.",
            plan.Segments[0]);
    }

    [Fact]
    public void Prepare_合并英文连字符折行()
    {
        var input = "This is a state-\nof-the-art tool for multi-\nparagraph input.";
        var plan = TranslationTextProcessor.Prepare(input);

        Assert.Single(plan.Segments);
        Assert.Equal("This is a state-of-the-art tool for multi-paragraph input.", plan.Segments[0]);
    }

    [Fact]
    public void Prepare_合并中文OCR软换行不插多余空格()
    {
        var input = "在开发桌面翻译工具时，除了翻\n译质量之外，还需要关注启动速\n度、内存占用以及准确率。";
        var plan = TranslationTextProcessor.Prepare(input);

        Assert.Single(plan.Segments);
        Assert.Equal("在开发桌面翻译工具时，除了翻译质量之外，还需要关注启动速度、内存占用以及准确率。", plan.Segments[0]);
    }

    [Fact]
    public void Prepare_保留空行标题冒号与列表项换行()
    {
        var input = "Features:\n- Global hotkey\n- Offline dictionary\n\n注意事项：\n1. 请勿关闭窗口。\n2. 保留换行。";
        var plan = TranslationTextProcessor.Prepare(input);

        Assert.Equal(
            new[]
            {
                "Features:",
                "- Global hotkey",
                "- Offline dictionary",
                "注意事项：",
                "1. 请勿关闭窗口。",
                "2. 保留换行。",
            },
            plan.Segments);

        // 7 个块：3 非空 + 1 空行 + 3 非空
        Assert.Equal(7, plan.Blocks.Count);
        Assert.True(plan.Blocks[3].IsBlank);
    }

    [Fact]
    public void Prepare_英文多句段按句切分且不误拆小数缩写文件名()
    {
        var input = "Dr. Smith tested v1.2.3 on App.xaml.cs (see e.g. notes). It uses 3.14 seconds! Does it work? Yes.";
        var plan = TranslationTextProcessor.Prepare(input);

        Assert.Equal(
            new[]
            {
                "Dr. Smith tested v1.2.3 on App.xaml.cs (see e.g. notes).",
                "It uses 3.14 seconds!",
                "Does it work?",
                "Yes.",
            },
            plan.Segments);
    }

    [Fact]
    public void Prepare_中文多句段按句末标点切分并保留引号()
    {
        var input = "他说：“先保存文件。”然后重启程序！这样行吗？应该可以。";
        var plan = TranslationTextProcessor.Prepare(input);

        Assert.Equal(
            new[]
            {
                "他说：“先保存文件。”",
                "然后重启程序！",
                "这样行吗？",
                "应该可以。",
            },
            plan.Segments);
    }

    [Fact]
    public void Prepare_无标点超长句按子句或词边界安全切分()
    {
        var longSentence = string.Join(", ", Enumerable.Repeat("word token limit buffer memory", 25));
        var plan = TranslationTextProcessor.Prepare(longSentence);

        Assert.True(plan.Segments.Count >= 3);
        Assert.All(plan.Segments, seg => Assert.True(seg.Length <= 320));
    }

    [Fact]
    public void Assemble_英译中清理中文标点空格与逗号并保留数字千分位()
    {
        var input = "First sentence. Second sentence.\r\n\r\nThird sentence.";
        var plan = TranslationTextProcessor.Prepare(input);

        var assembled = TranslationTextProcessor.Assemble(
            plan,
            new[]
            {
                "第一句 , 包含 1,000 个和 OCR, DPI 测试 。",
                "（ 第二句 ） 。",
                "第三句 ！",
            },
            DetectedLanguage.English);

        Assert.Equal(
            "第一句，包含 1,000 个和 OCR, DPI 测试。（第二句）。\r\n\r\n第三句！",
            assembled);
    }

    [Fact]
    public void Assemble_中译英句子间以空格连接()
    {
        var input = "第一句。第二句。\n\n第三句。";
        var plan = TranslationTextProcessor.Prepare(input);

        var assembled = TranslationTextProcessor.Assemble(
            plan,
            new[] { "First sentence.", "Second sentence.", "Third sentence." },
            DetectedLanguage.Chinese);

        Assert.Equal("First sentence. Second sentence.\n\nThird sentence.", assembled);
    }
}
