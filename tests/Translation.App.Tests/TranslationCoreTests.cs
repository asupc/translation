using System.IO;
using Translation.App;
using Xunit;

namespace Translation.App.Tests;

/// <summary>针对原生核心与真实 OPUS-MT 模型的集成验证；模型或原生 DLL 缺失时跳过。</summary>
public sealed class TranslationCoreTests
{
    private static (string ZhEn, string EnZh)? FindModels()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var zhEn = Path.Combine(directory.FullName, "models", "translation", "opus-mt-zh-en-int8");
            var enZh = Path.Combine(directory.FullName, "models", "translation", "opus-mt-en-zh-int8");
            if (File.Exists(Path.Combine(zhEn, "model.bin")) && File.Exists(Path.Combine(enZh, "model.bin")))
            {
                return (zhEn, enZh);
            }

            directory = directory.Parent;
        }

        return null;
    }

    private static bool NativeDllsPresent()
        => File.Exists(Path.Combine(AppContext.BaseDirectory, "translation_core.dll"))
            && File.Exists(Path.Combine(AppContext.BaseDirectory, "ctranslate2.dll"))
            && File.Exists(Path.Combine(AppContext.BaseDirectory, "dnnl.dll"));

    [SkippableFact]
    public async Task 真实模型_英译中走简体中文标签与标点清理()
    {
        var models = FindModels();
        Skip.If(models is null || !NativeDllsPresent(), "缺少翻译模型或原生 DLL");

        using var core = new TranslationCore(models.Value.ZhEn, models.Value.EnZh);
        await core.InitializeAsync();

        var (translated, _) = await core.TranslateAsync(
            "Computer memory and open source license.",
            DetectedLanguage.English);

        Assert.Contains("内存", translated);
        Assert.Contains("开源许可证", translated);
        Assert.DoesNotContain(" 。", translated);
    }

    [SkippableFact]
    public async Task 真实模型_超长段落不截断不报位置编码越界()
    {
        var models = FindModels();
        Skip.If(models is null || !NativeDllsPresent(), "缺少翻译模型或原生 DLL");

        using var core = new TranslationCore(models.Value.ZhEn, models.Value.EnZh);
        await core.InitializeAsync();

        var longParagraph =
            "When building a desktop translation tool, developers often assume that a lightweight neural machine " +
            "translation model can handle every kind of input equally well. In practice, however, sentence-level " +
            "models trained primarily on general web crawls struggle badly with long technical passages. " +
            "First, they cannot track coreference across sentences when a second sentence refers to an earlier buffer. " +
            "Second, feeding an entire paragraph at once often causes dropped clauses, repetition, or abrupt truncation. " +
            "Third, if the text comes from OCR or a PDF document where lines wrap in the middle of a sentence, " +
            "splitting strictly on newline characters breaks grammatical structure. " +
            "Finally, even very long inputs exceeding five hundred tokens must complete reliably without crashing, " +
            "preserving paragraph boundaries and translating every single sentence to the very last word about open source software.";

        // 超过 512 token 的多段文本（复制两段并用空行隔开）
        var multiParagraph = longParagraph + "\n\n" + longParagraph;
        var (translated, _) = await core.TranslateAsync(multiParagraph, DetectedLanguage.English);

        var parts = translated.Split("\n\n");
        Assert.Equal(2, parts.Length);
        Assert.Equal(parts[0], parts[1]);
        Assert.Contains("软件", parts[1]);
    }

    [SkippableFact]
    public async Task 真实模型_无标点超长单行不报位置编码越界()
    {
        var models = FindModels();
        Skip.If(models is null || !NativeDllsPresent(), "缺少翻译模型或原生 DLL");

        using var core = new TranslationCore(models.Value.ZhEn, models.Value.EnZh);
        await core.InitializeAsync();

        // > 512 tokens 且没有任何句号与换行
        var runOn = string.Join(" ", Enumerable.Repeat("local offline translation buffer limit", 120));
        var (translated, _) = await core.TranslateAsync(runOn, DetectedLanguage.English);

        Assert.False(string.IsNullOrWhiteSpace(translated));
        Assert.True(translated.Length > 100);
    }

    [SkippableFact]
    public async Task 真实模型_中译英多句段落完整译出()
    {
        var models = FindModels();
        Skip.If(models is null || !NativeDllsPresent(), "缺少翻译模型或原生 DLL");

        using var core = new TranslationCore(models.Value.ZhEn, models.Value.EnZh);
        await core.InitializeAsync();

        var input = "在开发桌面翻译工具时，除了翻译质量之外，还需要关注启动速度。用户可以通过快捷键随时呼出翻译窗口。\n\n请勿在日志中记录剪切板内容。";
        var (translated, _) = await core.TranslateAsync(input, DetectedLanguage.Chinese);

        Assert.Contains("\n\n", translated);
        Assert.Contains("clipboard", translated, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task 真实模型_OCR折行文本合并后保持完整句意()
    {
        var models = FindModels();
        Skip.If(models is null || !NativeDllsPresent(), "缺少翻译模型或原生 DLL");

        using var core = new TranslationCore(models.Value.ZhEn, models.Value.EnZh);
        await core.InitializeAsync();

        var wrapped =
            "Press the hotkey to open the\n" +
            "translation window at any time\n" +
            "when you need to inspect\n" +
            "a memory leak in the process.";

        var (translated, _) = await core.TranslateAsync(wrapped, DetectedLanguage.English);

        Assert.DoesNotContain("\n", translated);
        Assert.Contains("翻译窗口", translated);
        Assert.Contains("内存泄漏", translated);
    }
}
