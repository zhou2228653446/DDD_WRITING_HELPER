using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using 编辑器.Mcp;
using 编辑器.Services;
using Xunit;

namespace 编辑器.Tests;

/// <summary>
/// AuthorStyleStore 的目录是静态的（SetDirForTests），多个测试类并行会互相踩。
/// 把用到它的类放进同一个 collection，xunit 就会串行执行。
/// </summary>
[CollectionDefinition("author-style-store")]
public class AuthorStyleStoreCollection { }

/// <summary>
/// 作者风格档案：多作者库 + 按书绑定（用户明确：模仿对象不止一个，
/// 不同书用不同作者的文风——所以档案一人一份、书通过 AuthorStyleId 绑定）。
/// </summary>
[Collection("author-style-store")]
public class AuthorStyleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "astyle-" + Guid.NewGuid().ToString("N")[..8]);

    public AuthorStyleTests()
    {
        AuthorStyleStore.SetDirForTests(_dir);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        // ★ 不要在这里 ClearDirForTests：override 一清空，Directory 立刻指向
        //   真实的 %APPDATA%/TdxClaw/author_profiles，而另一个测试实例可能还在跑，
        //   结果把测试数据写进真实档案库（2026-11-24 踩过：余华档案被写入
        //   QuietMode=force / ShortParaMin=0.3）。目录删掉即可，下一个实例
        //   构造时会重新 SetDirForTests；进程结束 override 自然失效。
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>造一段合成语料：对话段/战斗段/环境段/日常段各若干，段落边界清晰。</summary>
    private static string SceneParagraph(string who, string scene) => scene switch
    {
        "对话" => $"{who}轻声道：“这里不该来，上面的意思还没有传下来，谁也不知道会有什么等着我们。”\n" +
                  $"另一个人淡淡地道：“我知道。可我等不起了，家里的药钱已经欠了三个月。”\n" +
                  $"{who}低声道：“那你还来？你就不怕把命也搭进去？”\n" +
                  $"“怕。”他说，“但必须来。”",
        "战斗" => $"{who}骤然出手，一拳轰出，劲风炸响，碎石崩飞。对方旋即侧身，躲过这一击，随即反手一掌拍来，掌风凌厉，激起漫天尘土。{who}冷哼一声，脚下连退三步，猛地咬牙再度冲上。",
        "环境" => $"山道蜿蜒，两侧古木参天。雾气缓缓弥漫开来，笼罩着整片谷地，远处的灯火在雾中若隐若现。风声呜咽，像是某种古老的呜鸣，久久不散。",
        _ => $"{who}洗了把脸，把桌上的书一页页翻过去。窗外天色渐渐暗了下来，他起身点灯，又坐了回去。日子就这么一天天过去。",
    };

    private static string Corpus(int chapters = 12)
    {
        var sb = new StringBuilder();
        var scenes = new[] { "对话", "战斗", "环境", "日常" };
        for (var i = 1; i <= chapters; i++)
        {
            sb.AppendLine(i % 2 == 0 ? $"第{i}章 试炼" : $"    第{i:000}章 试炼");   // 两种格式都要认
            // 每章两块，每块同场景连续 4 段（≈250 字）——真实语料里场景也是成片出现的，
            // 且同场景连续段落才能聚出足额窗口（跨场景聚窗判不准）
            var s1 = scenes[i % 4];
            var s2 = scenes[(i + 1) % 4];
            for (var k = 0; k < 8; k++)
            {
                sb.AppendLine(SceneParagraph("萧炎", k < 4 ? s1 : s2));
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    [Fact]
    public void 分章要认两种格式_并剔除广告行()
    {
        var text = "===分节阅读 1===\n斗破苍穹全集\n    作者：天蚕土豆\n    申明:本书由自网络收集整理\n\n" + Corpus();
        var chapters = AuthorStyleBuilder.SplitChapters(text);

        Assert.Equal(12, chapters.Count);
        Assert.DoesNotContain(chapters, c => c.Contains("申明"));
        Assert.DoesNotContain(chapters, c => c.Contains("分节阅读"));
        Assert.DoesNotContain(chapters, c => c.Contains("作者："));
        // 章节标题行本身不进正文
        Assert.DoesNotContain(chapters, c => c.Contains("第1章 试炼"));
    }

    [Fact]
    public void 指纹统计与签名词要落在合理区间()
    {
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(), "测试语料");

        Assert.Equal("测试作者", p.Id);   // 中文名直接当 Id
        Assert.True(p.SentenceMedian is > 2 and < 60, $"中位句长 {p.SentenceMedian}");
        Assert.True(p.DialogueRatio is > 0.05 and < 0.8, $"对话占比 {p.DialogueRatio}");
        // 语料里刻意塞了 旋即（战斗段）/淡淡（对话段）→ 必须进签名词表
        Assert.Contains(p.SignatureWords, w => w.Word == "旋即");
        Assert.Contains(p.SignatureWords, w => w.Word == "淡淡");
        // 引导语：轻声道/淡淡地道/低声道 是语料里显式写的
        Assert.Contains(p.DialogueTags, t => t == "轻声道" || t == "淡淡地道");
        // 新指纹：标点习惯、短句占比、对话节奏
        Assert.True(p.CommaPerSentence > 0.5, $"每句逗号 {p.CommaPerSentence}");
        Assert.True(p.ShortSentenceRatio > 0, $"短句占比 {p.ShortSentenceRatio}");
        Assert.True(p.DialogueRunMedian >= 1, $"引号段连发中位 {p.DialogueRunMedian}");
    }

    [Fact]
    public void 样本要按场景分桶_且剔除病态段()
    {
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(), "测试语料");

        Assert.NotEmpty(p.Samples);
        Assert.All(p.Samples, s =>
        {
            var chars = AuthorStyleBuilder.VisibleChars(s.Text);
            Assert.InRange(chars, 100, 400);
        });
        // 有对话语料就该挑出对话场景；多章语料还该有章首样本
        Assert.Contains(p.Samples, s => s.Scene == "对话交锋");
        Assert.Contains(p.Samples, s => s.Scene == "开篇起笔");
        Assert.Contains(p.Samples, s => s.Scene == "章末收束");
        Assert.True(p.Samples.Count <= AuthorStyleBuilder.MaxSamples);
        // 病态段（升华句）不该被选进来
        var pathological = "他知道，这一切才刚刚开始。命运的齿轮悄然转动。\n" + SceneParagraph("萧炎", "环境");
        var corpus = "第1章 试炼\n" + string.Join("\n\n", Enumerable.Repeat(pathological, 6)) + "\n" + Corpus(2);
        var p2 = AuthorStyleBuilder.Build("测试作者2", corpus, "测试");
        Assert.DoesNotContain(p2.Samples, s => s.Text.Contains("命运的齿轮"));
    }

    [Fact]
    public void 档案库按Id存取_多档案共存_非法Id拒收()
    {
        var p1 = AuthorStyleBuilder.Build("天蚕土豆", Corpus(), "语料A");
        var p2 = AuthorStyleBuilder.Build("烽火戏诸侯", Corpus(), "语料B");
        AuthorStyleStore.Save(p1);
        AuthorStyleStore.Save(p2);

        Assert.Equal(2, AuthorStyleStore.List().Count);
        Assert.Equal("天蚕土豆", AuthorStyleStore.Get("天蚕土豆")!.Name);
        Assert.Equal("烽火戏诸侯", AuthorStyleStore.Get("烽火戏诸侯")!.Name);

        // 路径穿越拒绝
        Assert.Null(AuthorStyleStore.Get("../evil"));
        Assert.False(AuthorStyleStore.Delete("../evil"));

        Assert.True(AuthorStyleStore.Delete("天蚕土豆"));
        Assert.Null(AuthorStyleStore.Get("天蚕土豆"));
        Assert.NotNull(AuthorStyleStore.Get("烽火戏诸侯"));
    }

    // ─────────────── 作者相似度（打分职能的新家）───────────────

    private const string LongStyleParagraph =
        "他缓缓地抬起了头，目光越过人群，落在了远处那座高塔的顶端，旋即在心底泛起了一阵难以名状的悸动。";

    private static string LongStyleCorpus(int chapters = 10)
    {
        var sb = new StringBuilder();
        for (var i = 1; i <= chapters; i++)
        {
            sb.AppendLine($"第{i}章 试炼");
            // 每章 10 段 ≈ 450 字，须超过"太短当广告"的 300 字门槛
            for (var k = 0; k < 10; k++) sb.AppendLine(LongStyleParagraph);
        }
        return sb.ToString();
    }

    [Fact]
    public void 同风格文本得分高_相反风格得分低()
    {
        var profile = AuthorStyleBuilder.Build("测试作者", LongStyleCorpus(), "语料");

        // 同风格：同样的长句连缀 + 签名词按目标密度出现（千字各 1 次左右）
        var same = string.Join("\n", Enumerable.Repeat(LongStyleParagraph, 22));

        // 相反风格：短句剁节奏、签名词绝迹
        var opposite = string.Join("", Enumerable.Repeat("他看她。她低头。屋里很静。风起了。灯灭了。", 4));

        var s1 = AuthorStyleBuilder.ScoreSimilarity(profile, same).Score;
        var s2 = AuthorStyleBuilder.ScoreSimilarity(profile, opposite).Score;

        Assert.True(s1 >= 70, $"同风格只有 {s1}");
        Assert.True(s2 <= 50, $"相反风格也有 {s2}");
        Assert.True(s1 - s2 >= 20, $"区分度只有 {s1 - s2}");
    }

    [Fact]
    public void 病态句要扣相似度分()
    {
        var profile = AuthorStyleBuilder.Build("测试作者", LongStyleCorpus(), "语料");
        var clean = string.Join("\n", Enumerable.Repeat(LongStyleParagraph, 22));
        var withDisease = clean + "\n他知道，这一切才刚刚开始。命运的齿轮悄然转动。";

        Assert.True(
            AuthorStyleBuilder.ScoreSimilarity(profile, withDisease).Score
            < AuthorStyleBuilder.ScoreSimilarity(profile, clean).Score,
            "病态句没有扣分");
    }

    [Fact]
    public void 锚定块只放指纹与守则_样本单独成块()
    {
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(), "测试语料");
        p = p with { Rules = new[] { "章末用悬念句收束，不做总结升华。" } };

        var anchor = AuthorStyleBuilder.BuildAnchorBlock(p);

        Assert.Contains("作者文风锚定", anchor);
        Assert.Contains("测试作者", anchor);
        Assert.Contains("旋即", anchor);
        Assert.Contains("轻声道", anchor);
        Assert.Contains("作者守则", anchor);
        // ★ 稳定前缀里不能有原文样本：它每次请求都换，塞进缓存段会打断缓存。
        Assert.DoesNotContain("风格示例", anchor);
        Assert.DoesNotContain("对话交锋", anchor);
        Assert.Equal(anchor, AuthorStyleBuilder.BuildAnchorBlock(p));

        var samples = AuthorStyleBuilder.SelectSamples(p, "对话交锋", 7);
        var block = AuthorStyleBuilder.BuildSampleBlock(p, samples);
        Assert.NotEmpty(samples);
        Assert.Contains("本次风格示例", block);
        Assert.Contains("只学怎么写", block);
        Assert.Contains(samples[0].Text, block);
    }

    // ─────────────── 方案 B：可执行区间替代定性口号 ───────────────

    [Fact]
    public void 锚定块要给区间与反例_旧定性口号一条不留()
    {
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(), "测试语料")
                with { Rules = new[] { "章末不点题。" } };

        var anchor = AuthorStyleBuilder.BuildAnchorBlock(p);

        // 区间由档案统计值推导，不是写死的数字
        var lo = (int)Math.Round(p.SentenceMedian * 0.75);
        var hi = (int)Math.Round(p.SentenceMedian * 1.35);
        Assert.Contains($"{lo}~{hi} 字", anchor);
        Assert.Contains("【句子】", anchor);
        Assert.Contains("【段落】", anchor);
        Assert.Contains("【对话】", anchor);
        Assert.Contains("反例", anchor);
        Assert.Contains("作者守则", anchor);
        Assert.Contains("统计参照", anchor);
        Assert.Contains("以守则为准", anchor);  // 守则 > 区间 > 示例（2026-11-24 改：留手动覆盖口子）
        Assert.Contains("不要为凑长度把几句并成一段", anchor);
        Assert.DoesNotContain("允许少量更厚的段落", anchor);  // 这句曾把段长推到 72~115

        // 旧版口号是实测系统性偏短的元凶：数字说 1.8 个逗号，口号却叫「别连成长串」
        foreach (var slogan in new[]
                 {
                     "短句剁节奏", "瀑布流", "别把句子用逗号连成一长串",
                     "句号换气", "长句连缀铺陈", "对话一两段就切回叙述",
                 })
            Assert.DoesNotContain(slogan, anchor);

        // 仍是可缓存的稳定前缀：同档案两次构建一字不差、不含原文样本
        Assert.Equal(anchor, AuthorStyleBuilder.BuildAnchorBlock(p));
        Assert.DoesNotContain("本次风格示例", anchor);
        Assert.InRange(anchor.Length, 200, 1800);
    }

    [Fact]
    public void 区间按作者各自出数_不硬编码任何人的统计量()
    {
        var a = AuthorStyleBuilder.Build("甲", Corpus(4), "语料") with
        {
            SentenceMedian = 27, CommaPerSentence = 1.8, ParagraphMedian = 30,
            ParagraphP25 = 12, ParagraphP75 = 85,
            DialogueRatio = 0.14, ShortSentenceRatio = 0.07,
        };
        var b = a with
        {
            Id = "乙", Name = "乙", SentenceMedian = 43, CommaPerSentence = 4.2,
            ParagraphMedian = 60, DialogueRatio = 0.20, ShortSentenceRatio = 0.20,
        };

        var ba = AuthorStyleBuilder.BuildAnchorBlock(a);
        var bb = AuthorStyleBuilder.BuildAnchorBlock(b);

        Assert.Contains("20~36 字", ba);
        Assert.Contains("32~58 字", bb);
        Assert.Contains("1.5~2.0 个", ba);
        Assert.Contains("3.6~4.6 个", bb);
        Assert.Contains("带 2~3 个逗号", ba);   // 长句里的逗号数也按作者推导
        Assert.Contains("带 4~5 个逗号", bb);   // 不能给均值 4.2 的作者写「2~3 个」
        Assert.Contains("段长以 30 字为中心", ba);
        Assert.Contains("21~45 字", ba);        // 围绕中位值，不是照抄 12~85 的 P25~P75
        Assert.Contains("段长以 60 字为中心", bb);
        Assert.Contains("42~90 字", bb);
        Assert.DoesNotContain("12~85 字", ba);
        Assert.Contains("每千字约 140 字", ba);
        Assert.Contains("每千字约 200 字", bb);
        Assert.NotEqual(ba, bb);

        // 反例方向跟着档案走：短句作者防碎片，长句作者防匀速长句
        Assert.Contains("通篇碎片", ba);
        Assert.Contains("匀速长句", bb);
        Assert.DoesNotContain("匀速长句", ba);
        Assert.DoesNotContain("通篇碎片", bb);
        // 长句 + 低短句占比（天蚕土豆那类）也该防匀速长句，而不是防碎片
        var c = a with { Id = "丙", Name = "丙", SentenceMedian = 43, ShortSentenceRatio = 0.07 };
        Assert.Contains("匀速长句", AuthorStyleBuilder.BuildAnchorBlock(c));
    }

    // ─────────────── 样本池 / 动态选样 / 守则独立 ───────────────

    private static AuthorStyleProfile Pool(int count = 18) => new()
    {
        Id = "pool",
        Name = "池作者",
        Samples = Enumerable.Range(0, count).Select(i =>
            new AuthorStyleProfile.StyleSample(
                i % 2 == 0 ? "对话交锋" : "战斗冲突",
                $"这是第 {i} 段示例原文，用来验证按场景挑选与章号轮换是否稳定。他看着她，没有说话。")
            {
                Id = $"s{i + 1:00}",
                Source = $"第{i + 1}章",
                Note = "示范：短句白描",
                Fit = 0.8,
                Enabled = true,
            }).ToArray(),
    };

    [Fact]
    public void 样本池要带元数据_且每类场景可不止一段()
    {
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(20), "测试语料");

        Assert.NotEmpty(p.Samples);
        Assert.All(p.Samples, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Id));
            Assert.False(string.IsNullOrWhiteSpace(s.Source));
            Assert.False(string.IsNullOrWhiteSpace(s.Note));
            Assert.False(string.IsNullOrWhiteSpace(s.Text));
            Assert.InRange(s.Fit, 0, 1);
            Assert.True(s.Enabled);
        });
        Assert.Equal(p.Samples.Count, p.Samples.Select(s => s.Id).Distinct().Count());
        Assert.True(p.Samples.Count <= AuthorStyleBuilder.MaxSamples);
        // 同一场景允许多段：池不再是"每场景至多 1 段"
        Assert.True(p.Samples.GroupBy(s => s.Scene).Any(g => g.Count() > 1),
            "样本池没有扩起来，仍是每场景 1 段");
    }

    [Fact]
    public void 动态选样_同章稳定_换章轮换_场景命中()
    {
        var p = Pool();
        var a1 = AuthorStyleBuilder.SelectSamples(p, "对话交锋", 7);
        var a2 = AuthorStyleBuilder.SelectSamples(p, "对话交锋", 7);
        var b = AuthorStyleBuilder.SelectSamples(p, "对话交锋", 8);

        Assert.Equal(AuthorStyleBuilder.SamplesPerRequest, a1.Count);
        Assert.Equal(a1.Select(x => x.Id), a2.Select(x => x.Id));      // 同章反复生成完全一致
        Assert.All(a1, s => Assert.Equal("对话交锋", s.Scene));          // 只取命中场景的
        Assert.NotEqual(a1.Select(x => x.Id), b.Select(x => x.Id));      // 换章自动换组
        Assert.NotEqual(
            AuthorStyleBuilder.BuildSampleBlock(p, a1),
            AuthorStyleBuilder.BuildSampleBlock(p, b));
    }

    [Fact]
    public void 禁用样本不再入选_空池不报错()
    {
        var p = Pool(4);
        var first = p.Samples[0].Id;
        var disabled = p with
        {
            Samples = p.Samples.Select(s => s.Id == first ? s with { Enabled = false } : s).ToArray(),
        };
        Assert.DoesNotContain(AuthorStyleBuilder.SelectSamples(disabled, null, 3, 4),
            s => s.Id == first);

        var empty = p with { Samples = Array.Empty<AuthorStyleProfile.StyleSample>() };
        Assert.Empty(AuthorStyleBuilder.SelectSamples(empty, "对话交锋", 1));
        Assert.Equal("", AuthorStyleBuilder.BuildSampleBlock(empty,
            AuthorStyleBuilder.SelectSamples(empty, null, 1)));
    }

    [Fact]
    public void 场景归一与兜底判定()
    {
        Assert.Equal("战斗冲突", AuthorStyleBuilder.NormalizeScene("这一章是大战"));
        Assert.Equal("对话交锋", AuthorStyleBuilder.NormalizeScene("dialogue"));
        Assert.Equal("章末收束", AuthorStyleBuilder.NormalizeScene("章末收束"));
        Assert.Null(AuthorStyleBuilder.NormalizeScene("随便写点什么"));
        // 标题里带场景词时优先用标题，不被正文带偏
        Assert.Equal("开篇起笔", AuthorStyleBuilder.GuessScene("开篇 起笔", null, "无关的正文内容"));
    }

    [Fact]
    public void 守则独立保存_重算档案不覆盖()
    {
        var p = AuthorStyleBuilder.Build("守则作者", Corpus(4), "语料")
                with { Rules = new[] { "章末不点题。", "情绪外化成动作。" } };
        AuthorStyleStore.Save(p);

        // 模拟 style_profile_import：重算同名档案，Rules 为空
        var rebuilt = AuthorStyleBuilder.Build("守则作者", Corpus(4), "新语料");
        Assert.Empty(rebuilt.Rules);
        AuthorStyleStore.Save(rebuilt);

        var loaded = AuthorStyleStore.Get("守则作者")!;
        Assert.Equal(2, loaded.Rules.Count);
        Assert.Contains("章末不点题。", loaded.Rules);

        // 显式改写守则仍生效（rules.json 是唯一真相）
        AuthorStyleStore.SaveRules("守则作者", new[] { "只有一条。" });
        Assert.Single(AuthorStyleStore.Get("守则作者")!.Rules);
    }

    [Fact]
    public void 动态样本只进不可缓存段_缓存前缀跨章恒定()
    {
        var p = Pool();
        var stable = AuthorStyleBuilder.BuildAnchorBlock(p) +
                     "\n\n【项目设定】林守义，58 岁，北岬灯塔看守人。";

        var sys7 = AiPrompts.BuildSections("续写本章", stable,
            AuthorStyleBuilder.BuildSampleBlock(p, AuthorStyleBuilder.SelectSamples(p, null, 7)));
        var sys8 = AiPrompts.BuildSections("续写本章", stable,
            AuthorStyleBuilder.BuildSampleBlock(p, AuthorStyleBuilder.SelectSamples(p, null, 8)));

        // 第 0 段是可缓存前缀：不同章号必须一字不差，否则缓存全废
        Assert.True(sys7.Parts.Count >= 2);
        Assert.True(sys7.Parts[0].Cacheable);
        Assert.Equal(sys7.Parts[0].Text, sys8.Parts[0].Text);
        Assert.Contains("作者文风锚定", sys7.Parts[0].Text);
        Assert.DoesNotContain("本次风格示例", sys7.Parts[0].Text);

        // 原文样本在后面的不可缓存段；换章确实换了内容
        var vol7 = string.Join("\n", sys7.Parts.Skip(1).Select(x => x.Text));
        var vol8 = string.Join("\n", sys8.Parts.Skip(1).Select(x => x.Text));
        Assert.Contains("本次风格示例", vol7);
        Assert.NotEqual(vol7, vol8);
    }

    [Fact]
    public void 续写空章时_场景要从上章末尾推断_不再退化成全池轮换()
    {
        var outline = "第1章 雨夜：巡视灯塔，海面起雾。\n" +
                      "第2章 来信：补给船带来一封信，屋里很静。";
        var prev = "他轻声道：“明天还会来吗？”\n“会。”另一个人淡淡地道：“船总要靠岸的。”\n" +
                   "他低声道：“那就再等一夜。”\n“等吧。”他说。";
        var p = new NovelProject { ChapterOutline = outline };
        p.Chapters.Add(new Chapter { ChapterNumber = 1, Title = "雨夜", Content = prev });

        // 第 2 章是刚建的空章：标题、大纲行、指令里都没有场景词
        using var doc = JsonDocument.Parse("{}");
        var scene = AiTools.ResolveScene(p, doc.RootElement, "写本章正文。", 2, "来信", "");

        Assert.Contains("来信", AiTools.ChapterOutlineLine(outline, 2)!);
        Assert.Equal("对话交锋", scene);   // 来自上一章末尾的对话段落投票

        // 显式 scene 参数仍然最高优先
        using var doc2 = JsonDocument.Parse("{\"scene\":\"战斗冲突\"}");
        Assert.Equal("战斗冲突",
            AiTools.ResolveScene(p, doc2.RootElement, "写本章正文。", 2, "来信", ""));
    }

    [Fact]
    public void 场景未知时样本要跨场景分层_不能整组落在同一类()
    {
        var p = new AuthorStyleProfile
        {
            Id = "six",
            Name = "六类",
            Samples = AuthorStyleBuilder.SceneOrder.SelectMany((sc, si) =>
                Enumerable.Range(0, 3).Select(k =>
                    new AuthorStyleProfile.StyleSample(sc, $"{sc}第{k}段示例原文，内容足够长以便通过检查。")
                    {
                        Id = $"s{si}{k}", Source = $"第{si * 3 + k + 1}章", Enabled = true,
                    })).ToArray(),
        };

        var picked = AuthorStyleBuilder.SelectSamples(p, null, 2);
        Assert.Equal(3, picked.Count);
        Assert.Equal(3, picked.Select(x => x.Scene).Distinct().Count());
        // 分层抽样同样要确定性：同一章反复生成不能换组
        Assert.Equal(picked.Select(x => x.Id),
            AuthorStyleBuilder.SelectSamples(p, null, 2).Select(x => x.Id));
    }

    // ─────────────── 引导语：人名不得进提示词 ───────────────

    [Theory]
    [InlineData("齐夏说道", "说道")]        // 人名 + 说话动词 + 道 → 剥掉人名
    [InlineData("俊南问道", "问道")]
    [InlineData("家劲说道", "说道")]
    [InlineData("他说道", "说道")]
    [InlineData("低声说道", "低声说道")]    // 方式状语是风格信号，要保留
    [InlineData("开口问道", "开口问道")]
    [InlineData("冷笑道", "冷笑道")]
    [InlineData("轻声道", "轻声道")]        // 不含说话动词，原样返回
    [InlineData("淡淡地道", "淡淡地道")]
    [InlineData("补充道", "补充道")]
    [InlineData("说道", "说道")]
    public void 引导语规范化_剥人名但不剥方式词(string raw, string expected)
        => Assert.Equal(expected, AuthorStyleBuilder.NormalizeTag(raw));

    [Fact]
    public void 锚定块里不得出现角色名式引导语()
    {
        // 语料里刻意让人名紧贴「说道」——旧正则会把「张三说道」整块收进引导语表，
        // 写进锚定块等于把别的书的角色名当模板（《十日终焉》实测穿帮）。
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(), "测试语料");

        Assert.DoesNotContain(p.DialogueTags, t => t.Contains('张') || t.Contains('李'));
        var anchor = AuthorStyleBuilder.BuildAnchorBlock(p);
        Assert.DoesNotContain("张三说道", anchor);
    }

    [Fact]
    public void 高对话档案要写成主要推进手段_低对话仍给下限()
    {
        // 实测踩过：32% 的档案配「至少安排一两处人物交谈」，生成只有 12.9%。
        // 比例与措辞必须同向，否则模型只抓那句容易执行的下限。
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(), "测试语料");

        var hi = AuthorStyleBuilder.BuildAnchorBlock(p with { DialogueRatio = 0.32 });
        Assert.Contains("对话是主要推进手段", hi);
        Assert.Contains("每三段", hi);
        Assert.Contains("每千字约 320 字", hi);
        Assert.DoesNotContain("至少安排一两处人物交谈", hi);

        var lo = AuthorStyleBuilder.BuildAnchorBlock(p with { DialogueRatio = 0.14 });
        Assert.Contains("至少安排一两处人物交谈", lo);
        Assert.DoesNotContain("对话是主要推进手段", lo);
    }

    // ─────────────── A/B：场景绑定锚定 + 长短两极取样 ───────────────

    [Fact]
    public void 场景绑定锚定不再报CV数字_且保留禁止项()
    {
        // 直接要求"句长有起伏"会换来长-短-长-短的机械顿挫，
        // 所以实验分支只绑定场景，不给 CV 数字，并写明禁止项。
        var p = AuthorStyleBuilder.Build("测试作者", Corpus(), "测试语料");
        var byNumber = AuthorStyleBuilder.BuildAnchorBlock(p);
        var byScene = AuthorStyleBuilder.BuildAnchorBlock(p, sceneBound: true);

        Assert.Contains("句长 CV", byNumber);
        Assert.DoesNotContain("句长 CV", byScene);
        Assert.DoesNotContain("长短要有起伏", byScene);
        Assert.Contains("句长跟着场景走", byScene);
        Assert.Contains("为顿挫而顿挫", byScene);
        Assert.NotEqual(byNumber, byScene);
    }

    [Fact]
    public void 两极取样同时给到短句密集与长句铺陈()
    {
        var samples = new List<AuthorStyleProfile.StyleSample>();
        for (var i = 0; i < 6; i++)
            samples.Add(new AuthorStyleProfile.StyleSample("日常推进",
                string.Concat(Enumerable.Repeat("他慢慢走了。", 20)))
            { Id = $"short{i}", Enabled = true });
        var longSentence = "风从远处的山脊上慢慢吹下来，带着雨后泥土和青草的气味，把院子里那盏灯吹得轻轻摇晃。";
        for (var i = 0; i < 6; i++)
            samples.Add(new AuthorStyleProfile.StyleSample("环境氛围",
                string.Concat(Enumerable.Repeat(longSentence, 6)))
            { Id = $"long{i}", Enabled = true });

        var p = new AuthorStyleProfile { Id = "t", Name = "测试", Samples = samples };

        var picked = AuthorStyleBuilder.SelectSamples(p, "对话交锋", 3, 3, spread: true);
        Assert.Equal(3, picked.Count);
        Assert.Contains(picked, x => x.Id.StartsWith("short"));
        Assert.Contains(picked, x => x.Id.StartsWith("long"));
        // 同一章重复生成必须同一组（章内连贯）
        Assert.Equal(picked.Select(x => x.Id),
            AuthorStyleBuilder.SelectSamples(p, "对话交锋", 3, 3, spread: true).Select(x => x.Id));
    }

    // ─────────────── 样本增强：大池互补选样 / 对照卡 / 本书自锚 / 本地门控 ───────────────

    [Fact]
    public void 互补选样_结合查询相关性与节奏反差并优先置顶样本()
    {
        var p = new AuthorStyleProfile
        {
            Id = "comp",
            Name = "互补作者",
            Samples = new[]
            {
                new AuthorStyleProfile.StyleSample("对话交锋",
                    "“茶凉了。”他低声道。“凉了就倒掉。”她看着窗外的雨丝，淡淡地道。")
                { Id = "s01", Source = "第1章", Fit = 0.70, Enabled = true },
                new AuthorStyleProfile.StyleSample("对话交锋",
                    "“你把账本放在哪儿了？昨晚我明明看见你锁进了柜子最底层，怎么今天一早打开里面只剩半截蜡烛和一封没署名的信？”他压低声音问道。")
                { Id = "s02", Source = "第2章", Fit = 0.72, Enabled = true },
                new AuthorStyleProfile.StyleSample("对话交锋",
                    "“账本不在柜子里，也不在书房。”她慢条斯理地把茶杯推过去，“你真以为我不知道昨晚有人翻过院墙？”")
                { Id = "s03", Source = "第3章", Fit = 0.85, Enabled = true },
                new AuthorStyleProfile.StyleSample("对话交锋",
                    "“走。”“去哪？”“码头的旧仓库。”")
                { Id = "u01", Source = "用户定稿", Fit = 0.65, Enabled = true, Pinned = true },
                new AuthorStyleProfile.StyleSample("章末收束",
                    "门外忽然传来一声极轻的扣门声，像是有人用指节敲了两下木板，随即归于死寂。")
                { Id = "s04", Source = "第4章·结尾", Fit = 0.80, Enabled = true },
            },
        };

        var picked = AuthorStyleBuilder.SelectSamplesForRequest(
            p, "对话交锋", chapterNumber: 5,
            query: "审问账本与昨晚翻院墙的人，节奏要张弛有度",
            count: 3, complementary: true);

        Assert.Equal(3, picked.Count);
        Assert.Contains(picked, x => x.Id == "u01");                       // 置顶样本入选
        Assert.Equal(3, picked.Select(x => x.Id).Distinct().Count());      // 不重复
        // 确定性：同章同查询结果一致
        var again = AuthorStyleBuilder.SelectSamplesForRequest(
            p, "对话交锋", chapterNumber: 5,
            query: "审问账本与昨晚翻院墙的人，节奏要张弛有度",
            count: 3, complementary: true);
        Assert.Equal(picked.Select(x => x.Id), again.Select(x => x.Id));

        // 取消置顶后，大纲含「结尾/悬念」时槽位 3 自动补充章末收束结构样本
        var noPin = p with
        {
            Samples = p.Samples.Select(s => s with { Pinned = false, Id = s.Id == "u01" ? "s05" : s.Id }).ToArray(),
        };
        var withEnd = AuthorStyleBuilder.SelectSamplesForRequest(
            noPin, "对话交锋", chapterNumber: 5,
            query: "两人对峙后在章末留下悬念结尾", count: 3, complementary: true);
        Assert.Contains(withEnd, x => x.Scene == "章末收束");
    }

    [Fact]
    public void 改写对照卡独立持久化_重算档案不覆盖_且可拼入缓存段()
    {
        var p = AuthorStyleBuilder.Build("对照作者", Corpus(4), "语料");
        AuthorStyleStore.Save(p);

        var rAdd = AuthorStyleTools.Samples(null!, JsonDocument.Parse($$"""
            {"id":"{{p.Id}}","action":"contrast_add","before":"他心中涌起一股难以言喻的情绪，嘴角勾起一抹冰冷的弧度。","after":"他把茶碗往桌沿一磕，水溅出来半寸，没看她。","note":"外化情绪，去掉僵笑弧度"}
            """).RootElement);
        Assert.False(rAdd.IsError);

        // 模拟重新 import 覆盖主档案：对照卡必须完整保留
        var rebuilt = AuthorStyleBuilder.Build("对照作者", Corpus(4), "新语料");
        AuthorStyleStore.Save(rebuilt);

        var loaded = AuthorStyleStore.Get(p.Id)!;
        Assert.Single(loaded.Contrasts);
        var contrastBlock = AuthorStyleBuilder.BuildContrastBlock(loaded);
        Assert.Contains("同题材改写对照", contrastBlock);
        Assert.Contains("常规AI腔", contrastBlock);
        Assert.Contains("对照作者式", contrastBlock);

        // 清理对照卡
        var rDel = AuthorStyleTools.Samples(null!, JsonDocument.Parse($$"""
            {"id":"{{p.Id}}","action":"contrast_delete","sample":"c01"}
            """).RootElement);
        Assert.False(rDel.IsError);
        Assert.Empty(AuthorStyleStore.Get(p.Id)!.Contrasts);
    }

    [Fact]
    public void 本书高分自锚_挑高契合度前文并排除上章末尾重叠区()
    {
        var profile = AuthorStyleBuilder.Build("自锚作者", LongStyleCorpus(), "语料");
        var goodBlock = string.Join("\n", Enumerable.Repeat(LongStyleParagraph, 8));
        var weakTail = string.Join("", Enumerable.Repeat("他看她。她低头。灯灭了。命运的齿轮悄然转动。", 22));

        var proj = new NovelProject();
        proj.Chapters.Add(new Chapter { ChapterNumber = 1, Title = "第一章", Content = goodBlock });
        proj.Chapters.Add(new Chapter
        {
            ChapterNumber = 2,
            Title = "第二章",
            // 前半段高质量，末尾 900+ 字是低质量/前情末尾区
            Content = goodBlock + "\n" + weakTail,
        });

        var self = AuthorStyleBuilder.SelectBookSelfSamples(proj, profile, currentChapterNumber: 3, maxCount: 1);
        Assert.Single(self);
        Assert.DoesNotContain("命运的齿轮", self[0].Text);
        Assert.Contains("本书第", self[0].Source);

        var block = AuthorStyleBuilder.BuildSampleBlock(profile,
            AuthorStyleBuilder.SelectSamples(profile, null, 3),
            bookSelfSamples: self);
        Assert.Contains("本书高分自锚", block);
        Assert.Contains(self[0].Text, block);
    }

    [Fact]
    public void 本地风格门控_干净文本通过_病态或堆砌触发微调()
    {
        var profile = AuthorStyleBuilder.Build("门控作者", LongStyleCorpus(), "语料");
        var clean = string.Join("\n", Enumerable.Repeat(LongStyleParagraph, 18));
        var ok = AuthorStyleBuilder.EvaluateStyleGuard(profile, null, clean);
        Assert.False(ok.NeedsPolish);
        Assert.True(ok.Score >= 65);

        // 注入病态句 + 签名词「缓缓」暴涨堆砌
        var bad = string.Join("\n", Enumerable.Repeat("他缓缓地看了一眼，缓缓地走过去，缓缓地坐下。", 8))
                  + "\n他知道，这一切才刚刚开始。命运的齿轮悄然转动。";
        var guard = AuthorStyleBuilder.EvaluateStyleGuard(profile, null, bad);
        Assert.True(guard.NeedsPolish);
        Assert.NotEmpty(guard.Issues);
        Assert.Contains("清除文中的", guard.FixInstructions);
    }
}
