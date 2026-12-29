namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 段：管线的最小处理单位，也是 ASR → 翻译 → TTS 之间唯一的文字契约载体（D-03）。
/// 契约见 docs/翻译流水线设计.md §1：状态只能按 <see cref="CanAdvance"/> 的迁移表推进；
/// 所有时间戳取自会话单调时钟（起点为采集开始），禁止使用本地时间（FR-702、NFR-11）。
/// </summary>
public sealed class Segment
{
    public Segment(
        string id,
        Language sourceLanguage,
        TimeSpan pcmStart,
        TimeSpan pcmEnd,
        TimeSpan? commitTriggeredAt = null,
        bool forcedTruncation = false,
        SegmentAudioOrigin audioOrigin = SegmentAudioOrigin.LocalVad)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (pcmEnd <= pcmStart)
        {
            throw new ArgumentOutOfRangeException(nameof(pcmEnd), pcmEnd, "段尾时间必须晚于段首时间。");
        }

        Id = id;
        SourceLanguage = sourceLanguage;
        PcmStart = pcmStart;
        PcmEnd = pcmEnd;
        CommitTriggeredAt = commitTriggeredAt;
        // 不变式：强制截断标记由来源唯一决定（E-8）。旧构造点只传 forcedTruncation=true 时视为强制截断来源，
        // 保证既有调用与既有单测行为不变；显式来源（含 StopFlush / SplitShare）以来源为准。
        AudioOrigin = audioOrigin == SegmentAudioOrigin.LocalVad && forcedTruncation
            ? SegmentAudioOrigin.ForcedTruncation
            : audioOrigin;
        ForcedTruncation = AudioOrigin is not SegmentAudioOrigin.LocalVad
            and not SegmentAudioOrigin.ServerSentenceEnd;
    }

    /// <summary>会话内唯一的段标识，用于日志、字幕与会话记录对齐（NFR-11）。</summary>
    public string Id { get; }

    public Language SourceLanguage { get; }

    /// <summary>目标语言由源语言唯一确定：中→英、英→中（D-04）。</summary>
    public Language TargetLanguage => SourceLanguage == Language.Zh ? Language.En : Language.Zh;

    /// <summary>段音频在采集流中的起点偏移。</summary>
    public TimeSpan PcmStart { get; }

    /// <summary>段音频在采集流中的终点偏移，即「源语音结束」的单调时刻、SL 的起算点（需求 §2）。</summary>
    public TimeSpan PcmEnd { get; }

    /// <summary>
    /// 送翻信号产生的会话时刻（提前送翻）：服务端 <c>sentence_end</c> 到达、或本地 10s 音频上限触发截断的时刻。
    /// 逐段识别（本地切段）的段没有这个打点，为 null。它用于统计「送翻信号 → 首帧译文」，
    /// 与 <see cref="Latency"/>（源语音结束 → 首帧译文）区分：后者仍以 <see cref="PcmEnd"/> 起算。
    /// </summary>
    public TimeSpan? CommitTriggeredAt { get; }

    /// <summary>
    /// 该段音频区间的来源（E-8）：决定导出里 <c>pcmEndBasis</c> 的取值，构造时确定、只读。
    /// </summary>
    public SegmentAudioOrigin AudioOrigin { get; }

    /// <summary>
    /// 该段是否由本地强制截断/停止冲刷/按句分摊产生（等价于 <see cref="AudioOrigin"/> 不属于
    /// <see cref="SegmentAudioOrigin.LocalVad"/> 与 <see cref="SegmentAudioOrigin.ServerSentenceEnd"/>）。
    /// 仅为兼容既有日志/TSV 语义保留，权威信息看 <see cref="AudioOrigin"/>。
    /// </summary>
    public bool ForcedTruncation { get; }

    /// <summary>
    /// 回声抑制命中方案（E-9）：仅 <see cref="SegmentDropReason.EchoSuppressed"/> 丢弃时非空，
    /// 由调度器用同一次 <see cref="EchoDecision"/> 写入一次；对外只读，只能经 <see cref="MarkEchoStrategy"/> 写。
    /// </summary>
    public EchoSuppressionStrategy? EchoStrategy => _echoStrategy;

    private EchoSuppressionStrategy? _echoStrategy;

    public SegmentState State { get; private set; } = SegmentState.Captured;

    /// <summary>该段的唯一原文（FR-204）：同时用于翻译、字幕与记录，只在进入 Recognized 后写入。</summary>
    public string? SourceText { get; private set; }

    /// <summary>整段译文（FR-301、D-11），只在进入 Translated 后写入。</summary>
    public string? TranslatedText { get; private set; }

    /// <summary>以 Dropped 结束时的原因；Completed 的段为 null。</summary>
    public SegmentDropReason? DropReason { get; private set; }

    /// <summary>丢弃时的补充说明（阶段、错误摘要，不含密钥），供日志与会话记录使用（NFR-11）。</summary>
    public string? DropDetail { get; private set; }

    public TimeSpan? RecognitionStartedAt { get; private set; }

    public TimeSpan? RecognitionCompletedAt { get; private set; }

    public TimeSpan? TranslationStartedAt { get; private set; }

    public TimeSpan? TranslationCompletedAt { get; private set; }

    public TimeSpan? SynthesisStartedAt { get; private set; }

    /// <summary>合成首帧音频到达的时刻，用于统计 TTS 首包。</summary>
    public TimeSpan? SynthesisFirstFrameAt { get; private set; }

    /// <summary>首帧译文音频送入输出设备的时刻，SL 的终点。</summary>
    public TimeSpan? FirstPlaybackFrameSubmittedAt { get; private set; }

    /// <summary>段进入终态（Completed / Dropped）的时刻。</summary>
    public TimeSpan? EndedAt { get; private set; }

    /// <summary>
    /// 段级延迟 SL（需求 §2）：源语音结束 → 首帧译文送入输出设备。
    /// 不播报模式下无播放打点（FR-407），返回 null，不计入 SL 样本。
    /// </summary>
    public TimeSpan? Latency => FirstPlaybackFrameSubmittedAt is { } submitted ? submitted - PcmEnd : null;

    /// <summary>状态迁移表：只允许沿管线推进，不允许跳阶段或回退。</summary>
    public static bool CanAdvance(SegmentState from, SegmentState to) => (from, to) switch
    {
        (SegmentState.Captured, SegmentState.Recognizing) => true,
        (SegmentState.Recognizing, SegmentState.Recognized) => true,
        (SegmentState.Recognized, SegmentState.Translating) => true,
        (SegmentState.Translating, SegmentState.Translated) => true,
        (SegmentState.Translated, SegmentState.Synthesizing) => true,
        (SegmentState.Translated, SegmentState.Completed) => true, // 不播报模式跳过合成（FR-407）
        (SegmentState.Synthesizing, SegmentState.Playing) => true,
        (SegmentState.Playing, SegmentState.Completed) => true,
        _ => false,
    };

    public static bool IsTerminal(SegmentState state) => state is SegmentState.Completed or SegmentState.Dropped;

    /// <summary>推进到下一状态并记录该状态对应的打点。</summary>
    public void Advance(SegmentState next, TimeSpan at)
    {
        if (!CanAdvance(State, next))
        {
            throw new InvalidOperationException($"段 {Id} 不允许从 {State} 迁移到 {next}。");
        }

        State = next;
        switch (next)
        {
            case SegmentState.Recognizing:
                RecognitionStartedAt = at;
                break;
            case SegmentState.Recognized:
                RecognitionCompletedAt = at;
                break;
            case SegmentState.Translating:
                TranslationStartedAt = at;
                break;
            case SegmentState.Translated:
                TranslationCompletedAt = at;
                break;
            case SegmentState.Synthesizing:
                SynthesisStartedAt = at;
                break;
            case SegmentState.Playing:
                FirstPlaybackFrameSubmittedAt = at;
                break;
            case SegmentState.Completed:
                EndedAt = at;
                break;
        }
    }

    /// <summary>丢弃该段：任何非终态都可以丢弃，结束原因必填（FR-205、FR-404）。</summary>
    public void Drop(SegmentDropReason reason, TimeSpan at, string? detail = null)
    {
        if (IsTerminal(State))
        {
            throw new InvalidOperationException($"段 {Id} 已处于终态 {State}，不能再丢弃。");
        }

        State = SegmentState.Dropped;
        DropReason = reason;
        DropDetail = detail;
        EndedAt = at;
    }

    /// <summary>
    /// 记录回声抑制命中方案（E-9）：只允许在段已按 <see cref="SegmentDropReason.EchoSuppressed"/> 丢弃后写一次，
    /// 取值必须与产生 <c>DropDetail</c> 的那次判定相同（调度器同一次调用内完成）。
    /// </summary>
    public void MarkEchoStrategy(EchoSuppressionStrategy strategy)
    {
        if (State != SegmentState.Dropped || DropReason != SegmentDropReason.EchoSuppressed)
        {
            throw new InvalidOperationException(
                $"段 {Id} 当前为 {State}（{DropReason}），只有回声抑制丢弃的段可以记录命中方案。");
        }

        if (_echoStrategy is not null)
        {
            throw new InvalidOperationException($"段 {Id} 已记录过回声抑制命中方案。");
        }

        _echoStrategy = strategy;
    }

    /// <summary>记录合成首帧到达时刻；仅合成中、且只能记录一次。</summary>
    public void MarkSynthesisFirstFrame(TimeSpan at)
    {
        if (State != SegmentState.Synthesizing)
        {
            throw new InvalidOperationException($"段 {Id} 当前为 {State}，只有合成中的段可以记录首帧。");
        }

        if (SynthesisFirstFrameAt is not null)
        {
            throw new InvalidOperationException($"段 {Id} 已记录过合成首帧。");
        }

        SynthesisFirstFrameAt = at;
    }

    /// <summary>写入唯一原文；只在识别完成（Recognized）后允许。</summary>
    public void SetSourceText(string text)
    {
        if (State != SegmentState.Recognized)
        {
            throw new InvalidOperationException($"段 {Id} 当前为 {State}，只有在识别完成后才能写入原文。");
        }

        SourceText = text;
    }

    /// <summary>写入译文；只在翻译完成（Translated）后允许。</summary>
    public void SetTranslatedText(string text)
    {
        if (State != SegmentState.Translated)
        {
            throw new InvalidOperationException($"段 {Id} 当前为 {State}，只有在翻译完成后才能写入译文。");
        }

        TranslatedText = text;
    }

    /// <summary>FR-206：识别文本为空或仅标点时，不进入翻译、不产生空播报。</summary>
    public static bool HasTranslatableText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Any(char.IsLetterOrDigit);
}
