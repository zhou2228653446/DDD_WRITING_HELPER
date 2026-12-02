using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using 编辑器.Services;

namespace 编辑器.Mcp;

/// <summary>
/// 把「AI 写作」暴露给 agent。
///
/// ★ 这一层是整个 MCP 的关键：agent 拿到的不是"一个通用大模型"，而是**本软件调好的那套
/// AI**：当前生效的提示词方案（小说/论文/公文）、设定集、五项贯穿设定、叙事视角硬约束，
/// 全都和界面里点「续写」时一模一样。否则 agent 另写一套提示词，写出来的东西和软件里
/// 的风格、设定必然对不上，等于两套系统在写同一本书。
/// </summary>
internal static class AiTools
{
    public static async Task<ToolResult> WriteAsync(
        Session s, NovelProject p, JsonElement args, JsonElement? progressToken = null)
    {
        // 生成是几十秒级的长任务。客户端给了 progressToken 就沿途推进度，
        // 否则用户那边全程黑屏——只能干等着，和卡死没有区别。
        void Report(int progress, int total, string message) =>
            McpServer.NotifyProgress(progressToken, progress, total, message);

        Report(0, 100, "正在组装上下文…");
        var task = NovelTools.Str(args, "task", "continue").Trim().ToLowerInvariant();
        var instruction = NovelTools.Str(args, "instruction");
        var number = NovelTools.Int(args, "number", -1);
        var maxTokens = NovelTools.Int(args, "maxTokens", 0);
        var writeBack = NovelTools.Bool(args, "writeBack", false);

        // ---- 1. 取 API 配置（和界面共用同一份 api_profiles.json）----
        ApiProfileManager? mgr = null;
        ApiConfig config;
        try
        {
            mgr = LoadProfiles();
            var want = NovelTools.Str(args, "profile");
            if (!string.IsNullOrWhiteSpace(want))
            {
                // 允许 agent 指定用哪一个配置（比如论文走 GPT、小说走 DeepSeek）
                config = mgr.Profiles.TryGetValue(want, out var chosen)
                    ? chosen
                    : throw new InvalidOperationException(
                        $"没有名为「{want}」的配置。已有的：{string.Join("、", mgr.GetProfileNames())}");
            }
            else
            {
                config = mgr.ActiveProfile
                         ?? throw new InvalidOperationException("没有已启用的 API 配置");
            }
        }
        catch (Exception ex)
        {
            return ToolResult.Fail(
                $"读取 API 配置失败：{ex.Message}\n" +
                "请先在软件里「AI 设置」配好服务商与 Key（MCP 与界面共用同一份配置），" +
                "或用 ai_config_check 查看当前配置状态。");
        }

        // ---- 2. 拼提示词（全部走 AiPrompts，与界面同源）----
        //
        // ★ 这一段刻意照抄 MainWindow 的三步：技能解析 → 上下文块 → 分段组装。
        // 早期版本在这里直接 `AiPrompts.Build(taskPrompt, contextBlock, contract)`，
        // 一次漏掉了三样东西：AI 写作记忆、参考文献库、技能。结果就是 README 承诺的
        // 「和界面里点按钮完全同源」是空的——agent 拿到的其实是一个少了记忆、
        // 少了文献约束、不带手法的裸调用。改这里时请对照 MainWindow.BuildSystemPrompt。

        // ★ 生成类（outline / character / background / chapter_outline / write_style）
        // 是"从零把一本书立起来"的那一步，界面有、MCP 原本没有——
        // agent 只能退化成 chat 随手编一段再塞进设定，不走专门提示词也不走结构化契约。
        // 这几条现在是 agent 独自完成一本小说的起点。
        //
        // 已有内容时改用 Expand 任务（在已有基础上完善而不是推翻），
        // 与界面 RequestAiForSettingAsync 的 isExpand 分支一致。
        var existing = ExistingSettingFor(p, task);
        var isExpand = !string.IsNullOrWhiteSpace(existing);

        var (taskKey, taskFallback, contractFallback) = task switch
        {
            "continue" => (AiPrompts.Keys.Continue, AiPrompts.Task.Continue, (string?)null),
            "polish" => (AiPrompts.Keys.Polish, AiPrompts.Task.Polish, null),
            "expand" => (AiPrompts.Keys.Expand, AiPrompts.Task.Expand, null),
            "review" => (AiPrompts.Keys.Review, AiPrompts.Task.Review, "只输出问题清单，不要改写正文。"),
            "setting_book" => (AiPrompts.Keys.SettingBook, AiPrompts.Task.SettingBook, null),
            "name" => (AiPrompts.Keys.Name, AiPrompts.Task.Name, null),
            "chat" => (AiPrompts.Keys.Chat, AiPrompts.Task.Chat, null),

            "outline" => (AiPrompts.Keys.Outline, AiPrompts.Task.Outline, AiPrompts.StructuredOutput),
            "chapter_outline" => (AiPrompts.Keys.ChapterOutline, AiPrompts.Task.ChapterOutline, AiPrompts.StructuredOutput),
            "character" => (AiPrompts.Keys.Character, AiPrompts.Task.Character, AiPrompts.StructuredOutput),
            "background" => (AiPrompts.Keys.Background, AiPrompts.Task.Background, AiPrompts.StructuredOutput),
            "write_style" => (AiPrompts.Keys.WriteStyle, AiPrompts.Task.WriteStyle, AiPrompts.StructuredOutput),
            _ => ("", "", null),
        };

        if (taskKey.Length == 0)
            return ToolResult.Fail(
                $"未知任务「{task}」。可选：continue（续写）/ polish（润色）/ expand（扩写）/ " +
                "review（一致性审稿）/ name（起名）/ chat（自由问答）/ " +
                "outline（全文大纲）/ chapter_outline（章节大纲）/ character（人物设定）/ " +
                "background（背景设定）/ write_style（文风）/ setting_book（补设定集）");

        // 界面在已有设定时走 Expand（完善），而不是让它重写一遍
        if (isExpand && taskKey is AiPrompts.Keys.Outline or AiPrompts.Keys.ChapterOutline
                              or AiPrompts.Keys.Character or AiPrompts.Keys.Background
                              or AiPrompts.Keys.WriteStyle)
        {
            taskKey = AiPrompts.Keys.Expand;
            taskFallback = AiPrompts.Task.Expand;
        }

        // preset：只覆盖**本次请求**用哪套提示词，不改全局设置。
        // 没有它，agent 想按任务切一套（比如长篇用 ultra_long_novel）就得改 store，
        // 顺带把界面里的方案也改掉——那是用户的东西，不该被动。
        var presetArg = NovelTools.Str(args, "preset").Trim();
        string? presetId = null;
        if (presetArg.Length > 0)
        {
            var known = PromptPresets.Find(presetArg) != null
                        || (AiPrompts.Store?.Exists(presetArg) ?? false);
            if (!known)
                return ToolResult.Fail(
                    $"没有叫「{presetArg}」的提示词方案。内置：novel / academic / official / general / ultra_long_novel；" +
                    "也可以传自定义方案的 id。");
            presetId = presetArg;
            taskFallback = AiPrompts.TextFor(presetId, taskKey);

            // 只有"用的是当前方案的结构化契约"时才替换；review 那种字面量契约保持原样
            if (contractFallback != null && contractFallback == AiPrompts.StructuredOutput)
                contractFallback = AiPrompts.TextFor(presetId, AiPrompts.Keys.StructuredOutput);
        }

        // sampling 三档：默认（按任务）/ legacy（改造前，A/B 对照）/
        // stable（低温稳定档，验收与一致性测量用）。默认行为一个字都不变。
        var samplingArg = NovelTools.Str(args, "sampling").Trim();
        var legacySampling = samplingArg.Equals("legacy", StringComparison.OrdinalIgnoreCase);
        var stableSampling = samplingArg.Equals("stable", StringComparison.OrdinalIgnoreCase);
        var sampling = legacySampling ? SamplingPresets.Legacy(task)
            : stableSampling ? SamplingPresets.Stable(task)
            : SamplingPresets.For(task);

        // 作者风格：三层覆盖——显式 style 参数 > 书的绑定（AuthorStyleId）> 不启用。
        // 显式传了不存在的 id 要当场报错（否则静默退回默认文风，agent 根本不知道）。
        // review 不注入：审稿要的是客观，不是模仿。
        string? styleId = NovelTools.Str(args, "style").Trim();
        if (styleId.Length == 0) styleId = p.AuthorStyleId;
        AuthorStyleProfile? styleProfile = null;
        if (styleId is { Length: > 0 } && task != "review")
        {
            styleProfile = AuthorStyleStore.Get(styleId);
            if (styleProfile == null)
                return ToolResult.Fail(
                    $"没有叫「{styleId}」的作者风格档案。style_profile_list 看现有档案，" +
                    "或 style_profile_import 从作品 txt 导入新的。");
        }

        // 混合档：段落与对话节奏取自另一份档案（书级绑定 AuthorRhythmId）。
        // 只在「本次用的就是本书绑定那份」时生效——请求级 style 临时覆盖时，
        // 不该悄悄带上另一份档案的版面节奏，否则 agent 换风格会得到意外的段落密度。
        AuthorStyleProfile? rhythmProfile = null;
        if (styleProfile != null
            && !string.IsNullOrWhiteSpace(p.AuthorRhythmId)
            && string.Equals(styleProfile.Id, p.AuthorStyleId, StringComparison.OrdinalIgnoreCase))
        {
            var rp = AuthorStyleStore.Get(p.AuthorRhythmId);
            if (rp != null && !string.Equals(rp.Id, styleProfile.Id, StringComparison.OrdinalIgnoreCase))
                rhythmProfile = rp;
        }

        // 本次风格示例：按场景命中 + 章号确定性轮换，只取 2~3 段，进**不可缓存段**。
        // ★ 缓存前缀只放指纹与守则（见 BuildAnchorBlock），不随章节变化——
        //   样本每次换也不打断 prompt caching，这正是 BuildSections 第三个参数的用途。
        // 场景优先级：ai_write 的 scene 参数 > 章节标题/本章大纲行/本次指令 >
        // 当前章正文末尾（扩写·润色）或上一章正文末尾（续写空章）。
        // ★ 续写时当前章是刚建的、正文为空，只看它会永远判不出场景、
        //   退化成全池轮换——真正决定"接下来写什么"的是上章末尾与本章大纲。
        string volatileStyle = "";
        string? styleScene = null;
        IReadOnlyList<AuthorStyleProfile.StyleSample>? styleSamples = null;
        IReadOnlyList<AuthorStyleProfile.StyleSample>? bookSelfSamples = null;
        // anchor 诊断参数（A/B/C）：
        //   scene  = 锚定块改成「句长跟场景走」+ 长短两极样本
        //   spread = 只换样本（长短两极），锚定块不动 —— 用来分离两个变量的作用
        // 默认（不传）= 多槽位互补选样 + 本章指令相关性打分 + 本书高分自锚。
        var anchorArg = NovelTools.Str(args, "anchor").Trim();
        var sceneBound = string.Equals(anchorArg, "scene", StringComparison.OrdinalIgnoreCase);
        var spreadOnly = string.Equals(anchorArg, "spread", StringComparison.OrdinalIgnoreCase);
        if (styleProfile != null)
        {
            var chapterForScene = number > 0
                ? p.Chapters.FirstOrDefault(c => c.ChapterNumber == number)
                : null;
            styleScene = ResolveScene(p, args, instruction, number,
                chapterForScene?.Title, chapterForScene?.Content);
            var queryHint = $"{chapterForScene?.Title} {ChapterOutlineLine(p.ChapterOutline, number)} {instruction}".Trim();
            styleSamples = (sceneBound || spreadOnly)
                ? AuthorStyleBuilder.SelectSamples(
                    styleProfile, styleScene, number > 0 ? number : 0,
                    spread: true)
                : AuthorStyleBuilder.SelectSamplesForRequest(
                    styleProfile, styleScene, number > 0 ? number : 0,
                    query: queryHint, complementary: true);
            // 混合档再取 1 段节奏档案的样本，与句式样本一起去重后分开标注用途。
            IReadOnlyList<AuthorStyleProfile.StyleSample>? rhythmSamples = null;
            if (rhythmProfile != null)
                rhythmSamples = AuthorStyleBuilder
                    .SelectSamples(rhythmProfile, styleScene, number > 0 ? number : 0, count: 1,
                        spread: sceneBound || spreadOnly)
                    .Where(x => styleSamples.All(y => y.Text != x.Text))
                    .ToList();
            if (task is "continue" or "polish" or "expand" && number > 1)
                bookSelfSamples = AuthorStyleBuilder.SelectBookSelfSamples(
                    p, styleProfile, number, styleScene, maxCount: 1);
            volatileStyle = AuthorStyleBuilder.BuildSampleBlock(
                styleProfile, styleSamples, rhythmProfile?.Name, rhythmSamples, bookSelfSamples);
        }

        // 技能：界面在 AI 面板选一个，命中功能的生成就用该手法。MCP 侧同样要生效，
        // 否则「黄金三章」这类手法只在界面里有效，agent 写出来的是另一种调性。
        var skill = ResolveSkill(args, out var skillErr);
        if (skillErr != null) return ToolResult.Fail(skillErr);

        var taskPrompt = NovelSkillStore.ResolveTaskPrompt(skill, taskKey, taskFallback);
        var outputContract = NovelSkillStore.ResolveContract(skill, taskKey, contractFallback);

        // AI 记忆：界面注入 <项目目录>/.ai_memory/memory.md，MCP 早期传 null——
        // 作者沉淀过的偏好（「别写死主角」这类）agent 完全看不到。
        string? memory = null;
        try
        {
            var mem = new AiMemoryManager(p.FilePath);
            mem.Load();
            memory = mem.GetRawMemory();
        }
        catch (Exception ex)
        {
            // 记忆读不到不该让整次生成失败，退化成没有记忆
            Console.Error.WriteLine($"[mcp] 读取 AI 记忆失败（本次不带记忆）：{ex.Message}");
        }

        // 角色段：未启用长篇结构时 = 原来的全量人物设定（论文/公文同源不变）；
        // 启用后只留 Core 常驻，本章相关的 Arc/Guest 由下面的动态块补。
        var effectiveCharacters = ContextAssembler.BuildStableCharacters(p);
        var stable = AiPrompts.BuildContextBlock(
            p.FullOutline, p.ChapterOutline, effectiveCharacters,
            p.BackgroundSettings, p.WritingStyle, memory, p.NarrativeViewpoint, presetId);

        // 设定集：已勾选导出的设定集章节（世界观、年表、专有名词、伏笔等）自动拼进稳定前缀，
        // 避免 agent 写设定集后在常规续写/扩写时完全看不见。（审稿与设定集生成任务本身已单独处理，不重复拼）
        var sbBlock = task is "review" or "setting_book" ? "" : p.BuildSettingsBookContextBlock();
        if (!string.IsNullOrWhiteSpace(sbBlock))
            stable = (stable.Length > 0 ? stable + "\n\n" : "") +
                     AiPrompts.Section("设定集（已确认设定）", sbBlock).TrimEnd();

        // 参考文献库：界面在 BuildSystemPrompt 这个唯一收口点追加，论文方案下
        // AI 引用 [n] 只能出自库内、禁止编造。MCP 不追加的话，agent 让 AI 写的
        // 论文段落会凭空编造文献与 DOI——「零编造」在 MCP 侧就失效了。
        if (p.LiteratureLibrary != null && p.LiteratureLibrary.Count > 0)
            stable = (stable.Length > 0 ? stable + "\n\n" : "") +
                     LiteratureFormatter.BuildContextBlock(p.LiteratureLibrary);

        // 作者风格锚定段：放在稳定段**最前**——它是全篇的风格基调，设定块是参考资料。
        // 这里只有 L1 数值指令 + L3 守则（+ 可选同题材对照卡）；原文样本在下面的不可缓存段注入。
        if (styleProfile != null)
        {
            var anchor = AuthorStyleBuilder.BuildAnchorBlock(styleProfile, sceneBound, rhythmProfile);
            var contrast = AuthorStyleBuilder.BuildContrastBlock(styleProfile);
            stable = anchor + (string.IsNullOrWhiteSpace(contrast) ? "" : "\n\n" + contrast) + "\n\n" + stable;
        }

        // ★ 必须用 BuildSections 而不是 Build：
        // Build 会 Flatten 成单段字符串，再经 SystemPrompt.FromText 隐式转换时**整段**
        // 被标成可缓存；而任务段每次请求都可能不同，前缀永远对不上——缓存命中率≈0，
        // 还要按 1.25 倍付写入价。分段后只有「身份 + 设定」那段打断点，才真的能命中。
        // volatileContext 以前传 null：现在放本次的 2~3 段原文样本。
        // 它属于"每章都变"的那一类，进不可缓存段；稳定前缀一个字都不动。
        var system = AiPrompts.BuildSections(taskPrompt, stable, volatileStyle, outputContract, presetId);

        // ---- 3. 拼 user 侧素材 ----
        var chapter = number > 0
            ? p.Chapters.FirstOrDefault(c => c.ChapterNumber == number)
            : null;
        if (number > 0 && chapter == null)
            return ToolResult.Fail($"没有第 {number} 章。用 chapters_list 看现有章节号。");

        var user = new StringBuilder();
        if (chapter != null)
        {
            user.AppendLine(AiPrompts.Section(
                task == "review" ? "待审章节正文" : "当前章节正文",
                $"第{chapter.ChapterNumber}章「{chapter.Title}」\n{chapter.Content}"));
        }

        // 续写与审稿：注入之前章节的梗概 + 紧邻上一章末尾 800 字，
        // 解决此前只截上章开头 800 字导致丢失上章结尾悬念、前情梗概字段形同虚设的问题。
        //
        // ★ 超长篇启用后换成"卷摘要 + 本章角色 + 近期梗概 + 上章尾巴"的动态块：
        //   固定 15 章在百万字规模下既不够（看不到卷级主线）又浪费（前 8 章之前的基本重复）。
        //   未启用时仍走原路径——论文/公文的章节梗概链一字不变。
        if (chapter != null && (task == "continue" || task == "review"))
        {
            if (p.HasUltraLong)
            {
                var window = ModelContextCatalog.Resolve(config.Model);
                var dynamicBlock = ContextAssembler.BuildDynamic(p, chapter.ChapterNumber, window);
                if (!string.IsNullOrWhiteSpace(dynamicBlock))
                {
                    user.AppendLine(AiPrompts.Section(
                        "本章动态上下文（卷目标 / 当前状态 / 登场角色 / 近期前情）", dynamicBlock));
                }
            }
            else
            {
                var priorBrief = p.BuildPriorChapterBrief(chapter.ChapterNumber, includePrevTail: true);
                if (!string.IsNullOrWhiteSpace(priorBrief))
                {
                    user.AppendLine(AiPrompts.Section("前情梗概与上章末尾（供衔接与跨章比对）", priorBrief));
                }
            }
        }

        // 审稿需要事实基准：设定集里的事实章就是"本书的真相"
        if (task == "review" && p.SettingsBook?.Chapters.Count > 0)
        {
            var factKeys = new[] { "characters", "relations", "glossary", "history", "world", "power", "foreshadow" };
            var facts = new StringBuilder();
            foreach (var c in p.SettingsBook.Chapters)
            {
                if (!factKeys.Contains(c.SourceKey)) continue;
                if (string.IsNullOrWhiteSpace(c.Content) || !c.IncludeInExport) continue;
                facts.AppendLine($"【{c.Title}】\n{c.Content}\n");
            }
            if (facts.Length > 0)
                user.AppendLine(AiPrompts.Section("设定集事实基准", facts.ToString()));
        }

        // 生成设定时把已有内容一起给过去——没有它，"完善"就无从谈起，
        // AI 只能凭空另写一份，把作者已经定好的东西推翻。
        if (isExpand && !string.IsNullOrWhiteSpace(existing))
            user.AppendLine(AiPrompts.Section("已有内容（在其基础上完善，不要推翻）", existing!));

        if (!string.IsNullOrWhiteSpace(instruction))
            user.AppendLine(AiPrompts.Section("作者的额外要求", instruction));

        if (user.Length == 0)
            user.AppendLine(instruction);

        // ---- 4. 调模型 ----
        // 输出预算：续写/扩写/对话/设定集默认给足 16384（适配推理模型思维链 + 3000~5000 字长章直出），
        // 润色/审稿按原文字数动态算（8192 ~ 16384），其余设定任务默认 8192。
        if (maxTokens <= 0)
        {
            // 输出预算统一给足（CompletionOptions.GenerousBudget = 10 万）：
            // 用户用的是便宜模型，输出这块不省——宁可一次写完，也不要被截断后
            // 走"自动续写"（慢，且两段接缝最容易出问题）。
            //
            // ★ 这里原本按任务分档，其中审稿/润色只给 8192~16384，撞上一个致命问题：
            //   推理模型（DeepSeek-R1 / v4 这类带思维链的）**思考过程也占 max_tokens**，
            //   额度被思考吃光后正文一个字都出不来，外层又当成"被截断"去自动续写，
            //   于是连转三轮、每轮几十秒仍是空手——用户看到的就是「审稿死循环」。
            //   统一给足之后这个问题自然消失：思考与正文都装得下。
            //
            // 真正的夹取在下游两处：按模型上下文窗口夹一次；服务端不接受则自动降档。
            maxTokens = CompletionOptions.GenerousBudget;
        }

        IApiService service = IsAnthropic(config)
            ? new AnthropicService(config)
            : new OpenAIService(config);

        var taskLabel = TaskDisplayLabel(task);
        var defaultWriteMode = task == "polish" ? "replace" : "append";
        var effectiveWriteMode = NovelTools.Str(args, "writeMode", defaultWriteMode).ToLowerInvariant();
        int latestInTokens = 0;
        int latestOutTokens = 0;
        string latestStreamText = "";
        long lastStreamPublishTick = 0;

        // 生成进度的说法：正文还没出来时（推理模型在思考）别报「0 字」——
        // 那会让界面像是卡住了。见上面 OnProgress / OnStreamText 的调用。
        static string StreamPhase(int outTok, int chars) =>
            chars > 0 ? $"已生成 {outTok} token · {chars} 字"
                      : $"正在思考… 已 {outTok} token";

        void PublishStream(string statusMsg, bool force = false)
        {
            var now = Environment.TickCount64;
            if (!force && now - lastStreamPublishTick < 180) return;
            lastStreamPublishTick = now;

            McpLiveBridge.Publish(new McpLiveEvent
            {
                EventType = "stream",
                ToolName = "ai_write",
                TaskName = task,
                ProjectPath = s.Path,
                ChapterNumber = number > 0 ? number : 0,
                SettingField = SettingTargetFor(task),
                WriteBack = writeBack,
                WriteMode = effectiveWriteMode,
                InputTokens = latestInTokens,
                OutputTokens = latestOutTokens,
                PreviewText = latestStreamText,
                Summary = statusMsg,
            });
        }

        PublishStream($"🤖 MCP AI 正在{taskLabel}{(number > 0 ? $"（第 {number} 章）" : "")}…", force: true);

        AiResult result;
        try
        {
            result = await service.CompleteTextAsync(
                user.ToString(),
                system,
                SamplingPresets.Apply(new CompletionOptions
                {
                    MaxTokens = maxTokens,
                    // 采样参数按任务给：续写/人物这类创意任务要高温度 + 重复惩罚，
                    // 否则模型总挑"最可能的下一句"，写出来就是一股套话味。
                    // 具体档位见 SamplingPresets（审稿仍然是 0.25，不给发挥空间）。
                    Model = config.Model,
                    // 阶段性提示（"连接不稳定，正在重试（1/4）"、"正在思考…"）直接推给客户端与桌面界面
                    OnNotice = msg =>
                    {
                        Report(0, 100, msg);
                        PublishStream($"🤖 MCP AI {taskLabel}：{msg}");
                    },
                    // 流式生成中：已产出的 token 数就是最自然的进度
                    OnProgress = (inTok, outTok) =>
                    {
                        latestInTokens = inTok;
                        latestOutTokens = outTok;
                        Report(outTok, maxTokens, $"已生成 {outTok} token");
                        // 推理模型思考期：正文还是空的，报「已生成 0 字」会让人以为卡死——
                        // 改成「正在思考」并把 token 数报出来（它在涨就说明在干活）。
                        PublishStream($"🤖 MCP AI 正在{taskLabel}{(number > 0 ? $"第 {number} 章" : "")}（{StreamPhase(outTok, latestStreamText.Length)}）");
                    },
                    OnStreamText = text =>
                    {
                        latestStreamText = text;
                        PublishStream($"🤖 MCP AI 正在{taskLabel}{(number > 0 ? $"第 {number} 章" : "")}（{StreamPhase(latestOutTokens, text.Length)}）");
                    },
                }, sampling));
        }
        catch (Exception ex)
        {
            return ToolResult.Fail($"调用模型失败：{ex.Message}");
        }

        if (!result.IsUsable)
        {
            // 出错时把服务端/本地的原因带出来——只说「没有可用内容」等于让 agent 瞎猜重试。
            var why = string.IsNullOrWhiteSpace(result.Text) ? "" : $"返回内容：{Session.Truncate(result.Text, 300)}\n";

            // ★ 推理模型把预算全花在思考上了（自动加大预算重试后仍然不够）。
            //   这种情况跟 Key / 地址无关，按「检查 Key」去排查纯属误导——
            //   给的是能直接照做的建议：让调用方显式传一个更大的 maxTokens。
            if (result.ReasoningExhausted)
                return ToolResult.Fail(
                    $"推理模型的思考过程把输出额度（{result.OutputTokens} token）用光了，正文还一个字没写。\n" +
                    "这不是 Key 或网络问题。可选做法：\n" +
                    $"· 本次调用显式传更大的 maxTokens（例如 {Math.Max(result.OutputTokens * 2, 16384)}）；\n" +
                    "· 或换用不带思维链的普通模型做这类短输出任务（审稿 / 润色尤其明显）；\n" +
                    "· 长章节先分段再审，别一次塞整章。");

            return ToolResult.Fail(
                $"模型没有返回可用内容。{(result.IsCanceled ? "（已取消）" : "（出错）")}\n{why}" +
                $"输出 token：{result.OutputTokens}\n" +
                "常见原因：Key 失效或欠费（401）、模型名不对（404）、服务商地址不通。\n" +
                "可在软件「AI 设置」里点测试连接确认（MCP 与界面共用同一份配置）。");
        }

        // 生成后本地风格门控：默认 report（零额外 token 成本，只做诊断）；
        // 显式传 guard=auto 且命中严重偏离/病态腔/单词堆砌时，自动触发一次定向微调。
        var finalGeneratedText = result.Text;
        var guardMode = NovelTools.Str(args, "guard", "report").Trim().ToLowerInvariant();
        AuthorStyleBuilder.StyleGuardReport? guardReport = null;
        var guardPolished = false;
        if (styleProfile != null && task is "continue" or "polish" or "expand" && guardMode != "off")
        {
            guardReport = AuthorStyleBuilder.EvaluateStyleGuard(styleProfile, rhythmProfile, finalGeneratedText);
            if (guardMode == "auto" && guardReport.NeedsPolish && !string.IsNullOrWhiteSpace(guardReport.FixInstructions))
            {
                PublishStream($"🤖 MCP AI 触发本地风格自检微调（当前契合 {guardReport.Score}/100）…", force: true);
                var polishPrompt =
                    "请对下面这段刚生成的小说正文做一次精准的文风局部微调。\n" +
                    "硬性要求：必须保留全部剧情事件、人物、设定细节与原有对话信息，不可删减情节或改成总结；只修正下面列出的文风偏差与病态句：\n" +
                    guardReport.FixInstructions +
                    "\n\n直接输出调整后的完整正文，不要标题、说明或点评：\n\n" +
                    finalGeneratedText;
                try
                {
                    var polished = await service.CompleteTextAsync(
                        polishPrompt,
                        system,
                        SamplingPresets.Apply(new CompletionOptions
                        {
                            MaxTokens = maxTokens,
                            Model = config.Model,
                        }, "polish"));
                    if (polished.IsUsable)
                    {
                        var origChars = AuthorStyleBuilder.VisibleChars(finalGeneratedText);
                        var newChars = AuthorStyleBuilder.VisibleChars(polished.Text);
                        if (newChars >= origChars * 0.6)
                        {
                            var newGuard = AuthorStyleBuilder.EvaluateStyleGuard(styleProfile, rhythmProfile, polished.Text);
                            if (newGuard.Score >= guardReport.Score || newGuard.Issues.Count < guardReport.Issues.Count)
                            {
                                finalGeneratedText = polished.Text;
                                guardReport = newGuard;
                                guardPolished = true;
                            }
                        }
                    }
                }
                catch { /* 微调失败不丢弃原稿 */ }
            }
        }

        // ★ 强制发布一次最终用量：stream 事件按 180ms 节流，服务商的 usage 分片
        //   常撞在节流窗口里被吃掉（mock 这类毫秒级响应必吃），而 done 事件不带 token——
        //   不发这一次，界面（桌面 / 网页）最后停在的可能还是「输入 0 + 输出 0」。
        //   此时 result 已到手，token 就是权威值。
        PublishStream($"🤖 MCP AI 已完成{taskLabel}（输入 {result.InputTokens} / 输出 {result.OutputTokens} token）", force: true);

        // 头部把"这次到底带了什么"摊开给 agent：技能/记忆/人物卡/设定集/文献有没有生效，一眼能看出来，
        // 不用猜——尤其是技能静默不生效这类问题，不显示就永远发现不了。
        // 文风这次到底用了哪一组样本，摊开给 agent —— 排查「相邻两章调性不一致」
        // 时不用猜：场景判定和样本轮换结果一眼可见。
        var sampleIds = (styleSamples ?? Array.Empty<AuthorStyleProfile.StyleSample>())
            .Concat(bookSelfSamples ?? Array.Empty<AuthorStyleProfile.StyleSample>())
            .Select(x => x.Id);
        var styleHead = styleProfile == null ? "" :
            $" · 文风={styleProfile.Name}" +
            (rhythmProfile == null ? "" : $" · 节奏={rhythmProfile.Name}") +
            $" · 场景={styleScene ?? "自动"}" +
            $" · 样本={string.Join(",", sampleIds)}" +
            (guardReport == null ? "" : $" · 契合={guardReport.Score}/100") +
            (guardPolished ? " · 自检微调=已触发" : "") +
            (sceneBound ? " · 锚定=场景绑定" : spreadOnly ? " · 锚定=两极样本" : "");
        var samplingLabel = legacySampling ? "legacy" : stableSampling ? "stable" : "default";
        var head = $"[task={task} · model={config.Model} · 采样={samplingLabel}" + styleHead +
                   $" · 技能={(skill == null ? "无" : skill.Name)}" +
                   $" · 人物卡={(p.Characters?.Count ?? 0)}张" +
                   $" · 设定集={(string.IsNullOrWhiteSpace(sbBlock) ? "无" : "已注入")}" +
                   $" · 记忆={(string.IsNullOrWhiteSpace(memory) ? "无" : "有")}" +
                   $" · 文献库={(p.LiteratureLibrary?.Count > 0 ? p.LiteratureLibrary.Count + " 篇" : "无")}" +
                   $" · 输入 {result.InputTokens} / 输出 {result.OutputTokens} token" +
                   (result.CachedInputTokens > 0 ? $" · 缓存命中 {result.CachedInputTokens}" : "") + "]\n\n";

        var body = head + finalGeneratedText;
        var guardTail = guardReport != null && guardReport.Issues.Count > 0
            ? $"\n【本地文风自检】{guardReport.Summary}"
            : "";

        // ---- 5. 可选写回 ----
        // 默认一律关闭：正文是作者的稿子，绝不能在 agent 没明确要求时替他改。
        // 真写回时同样要过防覆盖检查（Session.IsStale），和 chapter_write 一个规矩。

        // 设定类任务写回对应的设定字段（outline → 全文大纲，character → 人物设定 …）
        var settingTarget = SettingTargetFor(task);
        if (writeBack && settingTarget != null)
        {
            if (s.IsStale(out var staleSetting))
                return ToolResult.Fail(staleSetting.Text + "\n\n本次生成的内容**没有写入**（如下）：\n\n" + body);

            var appendSetting = NovelTools.Str(args, "writeMode", "replace")
                .Equals("append", StringComparison.OrdinalIgnoreCase);
            var oldText = ExistingSettingFor(p, task);
            var finalText = appendSetting && !string.IsNullOrWhiteSpace(oldText)
                ? oldText!.TrimEnd() + "\n" + finalGeneratedText
                : finalGeneratedText;

            s.Snapshot($"MCP ai_write({task})写入设定前");
            if (!NovelTools.ApplySettingField(p, settingTarget, finalText))
                return ToolResult.Fail($"设定字段「{settingTarget}」写不进去（未知字段）。");
            s.Save();

            return ToolResult.Ok(body +
                $"\n\n✅ 已{(appendSetting ? "追加到" : "覆盖")}「{settingTarget}」（{finalText.Length} 字）。");
        }

        if (writeBack && chapter != null && task is "continue" or "polish" or "expand")
        {
            if (s.IsStale(out var stale))
            {
                return ToolResult.Fail(
                    stale.Text + "\n\n本次生成的内容**没有写入**（正文如下，请人工确认后再写入）：\n\n" + body);
            }

            // 续写/扩写默认追加（接在后面），润色默认替换（改的就是这一章）
            var mode = NovelTools.Str(args, "writeMode",
                task == "polish" ? "replace" : "append").ToLowerInvariant();
            var append = mode != "replace";
            int before = chapter.WordCount;

            // 同 NovelTools.WriteChapter：必须在改 chapter.Content 之前存，
            // 否则这份快照记的已经是 AI 改写后的内容，回滚不回原稿。
            s.Snapshot($"MCP ai_write({task})写回第{chapter.ChapterNumber}章前");

            if (append)
            {
                var sep = chapter.Content.EndsWith('\n') || chapter.Content.Length == 0 ? "" : "\n";
                chapter.Content = chapter.Content + sep + finalGeneratedText;
            }
            else
            {
                chapter.Content = finalGeneratedText;
            }

            chapter.ModifiedDate = DateTime.Now;
            chapter.LastModified = DateTime.Now;
            s.Save();

            return ToolResult.Ok(body +
                $"\n\n✅ 已{(append ? "追加到" : "覆盖")}第{chapter.ChapterNumber}章「{chapter.Title}」：" +
                $"{before} 字 → {chapter.WordCount} 字（writeMode={mode}）。" + guardTail);
        }

        var hint = settingTarget != null
            ? $"（只返回文本，未写入设定。要落盘：再加 writeBack=true，" +
              $"或自行整理后用 settings_set 写入「{settingTarget}」。)"
            : "（只返回文本，未改动正文。要落盘：再调一次加 writeBack=true，" +
              "或自行整理后用 chapter_write 写入。）";

        return ToolResult.Ok(body + "\n\n" + hint + guardTail);
    }

    /// <summary>
    /// 判定本次写作的场景，决定从样本池取哪一类原文。
    /// 显式 scene 参数优先；之后是章节标题 / 本章大纲行 / 本次指令；
    /// 都没有场景词时，用**上章末尾**（续写空章）或当前章末尾（扩写·润色）做段落投票。
    /// </summary>
    internal static string? ResolveScene(NovelProject p, JsonElement args, string instruction,
        int number, string? title, string? currentContent)
    {
        var explicitScene = AuthorStyleBuilder.NormalizeScene(NovelTools.Str(args, "scene").Trim());
        if (explicitScene != null) return explicitScene;

        var outlineLine = ChapterOutlineLine(p.ChapterOutline, number);
        var byText = AuthorStyleBuilder.GuessScene(title, outlineLine ?? instruction, null);
        if (byText != null) return byText;

        // ★ 续写空章时当前章没有正文，真正决定"接下来写什么"的是上一章末尾。
        //   只看当前章的话，最常见的续写路径会永远判不出场景，退化成全池轮换。
        var prev = p.Chapters.Where(c => c.ChapterNumber < number)
            .MaxBy(c => c.ChapterNumber);
        var tail = !string.IsNullOrWhiteSpace(currentContent) ? currentContent : prev?.Content;
        return AuthorStyleBuilder.GuessScene(null, null, tail);
    }

    /// <summary>从章节大纲里取「第N章」那一行；没有章号时按行序兜底。</summary>
    internal static string? ChapterOutlineLine(string? outline, int number)
    {
        if (string.IsNullOrWhiteSpace(outline) || number <= 0) return null;
        var lines = outline.Split('\n').Where(l => l.Trim().Length > 0).ToList();
        foreach (var line in lines)
        {
            var m = Regex.Match(line, @"第\s*(\d+)\s*章");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n == number)
                return line.Trim();
        }
        return number <= lines.Count ? lines[number - 1].Trim() : null;
    }

    /// <summary>
    /// 解析本次要用哪个技能。
    ///
    /// 两种情况：
    ///   · agent 显式传 skill（名字/id，或 "none" 表示不用）→ 按名字找，找不到就报错并
    ///     列出当前方案可用的——静默回退到"没技能"会让 agent 以为手法生效了其实没有；
    ///   · 没传 → 用当前提示词方案记住的那个（界面里每个方案各记一个，切方案技能跟着切）。
    ///
    /// 只在**适用当前方案**的技能里挑：创作手法不该出现在论文方案下。
    /// </summary>
    private static NovelSkill? ResolveSkill(JsonElement args, out string? error)
    {
        error = null;
        var presetId = AiPrompts.Store?.ActivePresetId;
        var pool = NovelSkillStore.AvailableFor(NovelSkillStore.Load(ConfigDir()), presetId);

        var want = NovelTools.Str(args, "skill").Trim();
        if (want.Length == 0)
        {
            // 没指定就用方案记住的那个（与界面一致）
            var remembered = presetId == null ? null : AiPrompts.Store?.GetSkillFor(presetId);
            if (string.IsNullOrWhiteSpace(remembered)) return null;
            return pool.FirstOrDefault(x => string.Equals(x.Id, remembered, StringComparison.OrdinalIgnoreCase));
        }

        if (want.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;

        var hit = pool.FirstOrDefault(x =>
            string.Equals(x.Id, want, StringComparison.OrdinalIgnoreCase) ||
            x.Name.Contains(want, StringComparison.OrdinalIgnoreCase));

        if (hit == null)
        {
            error = $"没有匹配「{want}」的技能。" +
                    (pool.Count == 0
                        ? "当前提示词方案下没有可用技能。"
                        : $"当前方案可用：{string.Join("、", pool.Select(x => x.Name))}。") +
                    "（传 none 表示不用技能）";
        }
        return hit;
    }

    /// <summary>该生成任务对应的"已有内容"。非空表示这次是在已有基础上完善，而不是从零生成。</summary>
    private static string? ExistingSettingFor(NovelProject p, string task) => task switch
    {
        "outline" => p.FullOutline,
        "chapter_outline" => p.ChapterOutline,
        "character" => p.CharacterSettings,
        "background" => p.BackgroundSettings,
        "write_style" => p.WritingStyle,
        _ => null,
    };

    /// <summary>生成任务 → 要写回的设定字段（与 settings_set 同一套名字，走同一条写入路径）。</summary>
    internal static string? SettingTargetFor(string task) => task switch
    {
        "outline" => "full_outline",
        "chapter_outline" => "chapter_outline",
        "character" => "characters",
        "background" => "background",
        "write_style" => "writing_style",
        _ => null,
    };

    internal static string TaskDisplayLabel(string task) => task switch
    {
        "continue" => "续写",
        "polish" => "润色",
        "expand" => "扩写",
        "review" => "审稿",
        "setting_book" => "生成设定集",
        "name" => "生成角色名",
        "chat" => "写作问答",
        "outline" => "生成全文大纲",
        "chapter_outline" => "生成章节大纲",
        "character" => "生成人物设定",
        "background" => "生成背景设定",
        "write_style" => "生成文风设定",
        _ => task,
    };

    /// <summary>
    /// ai_config_check：让 agent 自己能诊断"为什么调不通"。
    /// ai_write 失败时最常见的原因是 Key 失效/欠费（401）或模型名不对（404），
    /// 如果只回一句「没有可用内容」，agent 只能盲目重试。这里把配置状态与（可选的）
    /// 真实连通性探测结果摊开给它看。
    ///
    /// ★ 安全：任何情况下都**不输出 Key 本身**，只给长度和是否为空。
    /// </summary>
    public static async Task<ToolResult> ConfigCheckAsync(JsonElement args)
    {
        ApiProfileManager mgr;
        try
        {
            mgr = LoadProfiles();
        }
        catch (Exception ex)
        {
            return ToolResult.Fail($"读取 API 配置失败：{ex.Message}\n配置目录：{ConfigDir()}");
        }

        var names = mgr.GetProfileNames();
        var sb = new StringBuilder();
        sb.AppendLine($"配置文件：{mgr.GetJsonPath()}");
        sb.AppendLine($"已配置：{names.Count} 个{(names.Count == 0 ? "（还没有配置过）" : "：" + string.Join("、", names))}");
        sb.AppendLine($"当前启用：{(string.IsNullOrWhiteSpace(mgr.ActiveProfileName) ? "（无）" : mgr.ActiveProfileName)}");

        var want = NovelTools.Str(args, "profile");
        var name = string.IsNullOrWhiteSpace(want) ? mgr.ActiveProfileName : want;
        if (string.IsNullOrWhiteSpace(name) || !mgr.Profiles.TryGetValue(name, out var cfg))
        {
            sb.AppendLine("\n⚠ 没有可用的配置。请在软件「AI 设置」里添加服务商与 Key。");
            return ToolResult.Ok(sb.ToString());
        }

        var key = cfg.ApiKey ?? "";
        var provider = ApiProviders.Find(cfg.Provider);
        sb.AppendLine();
        sb.AppendLine($"—— 配置「{name}」——");
        sb.AppendLine($"服务商：{provider?.Name ?? cfg.Provider ?? "（未填）"}（id={cfg.Provider}）");
        sb.AppendLine($"模型：{cfg.Model ?? "（未填）"}");
        sb.AppendLine($"地址：{cfg.ApiUrl ?? "（未填）"}");
        sb.AppendLine($"Key：{(key.Length == 0 ? "❌ 空" : $"已填（{key.Length} 字符）")}");

        var problems = new List<string>();
        if (key.Length == 0) problems.Add("Key 为空");
        if (string.IsNullOrWhiteSpace(cfg.Model)) problems.Add("没填模型名");
        if (string.IsNullOrWhiteSpace(cfg.ApiUrl)) problems.Add("没填接口地址");

        var probe = NovelTools.Bool(args, "probe", true);
        if (probe && problems.Count == 0)
        {
            sb.AppendLine("\n连通性探测：");
            IApiService service = IsAnthropic(cfg) ? new AnthropicService(cfg) : new OpenAIService(cfg);
            try
            {
                var r = await service.CompleteTextAsync(
                    "回复一个字：好",
                    "你是连通性测试。只回复一个字。",
                    new CompletionOptions { MaxTokens = 256, Temperature = 0, Model = cfg.Model ?? "" });

                if (r.IsUsable)
                {
                    sb.AppendLine($"✅ 通。模型回复：{Session.Truncate(r.Text.Trim(), 40)}" +
                                  $"（输入 {r.InputTokens} / 输出 {r.OutputTokens} token）");
                }
                else
                {
                    problems.Add("模型返回不可用");
                    sb.AppendLine($"❌ 调不通：{Session.Truncate(r.Text, 300)}");
                    sb.AppendLine("   常见原因：Key 失效或欠费（401）、模型名不存在（404）、地址不通。");
                }
            }
            catch (Exception ex)
            {
                problems.Add("请求异常");
                sb.AppendLine($"❌ 请求异常：{ex.Message}");
            }
        }

        sb.AppendLine();
        sb.AppendLine(problems.Count == 0
            ? "结论：配置看起来正常，可以直接用 ai_write。"
            : "结论：❌ " + string.Join("；", problems) + "。请在软件「AI 设置」里修正后再调用 ai_write。");

        return ToolResult.Ok(sb.ToString());
    }

    private static string ConfigDir() => NovelTools.ResolveConfigDirectory();

    private static ApiProfileManager LoadProfiles()
    {
        var mgr = new ApiProfileManager(Path.Combine(ConfigDir(), "api_profiles.json"));
        mgr.Load();
        return mgr;
    }

    private static bool IsAnthropic(ApiConfig c) =>
        ApiProviders.ResolveWire(c) == ApiWire.AnthropicMessages;
}
