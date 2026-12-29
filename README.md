# VoiceTranslator

> 桌面实时语音翻译软件：截取电脑上正在播放的系统声音（或麦克风输入），经「语音识别 → 翻译 → 语音合成」三段式管线翻成目标语言，并以语音方式实时播放出来。

本文档用于快速了解项目定位、目录结构、文档索引与当前进度。具体需求、架构与实施计划分别在 [docs/](docs/README.md) 下维护，本文件不重复其中的结论。

## 产品定位

面向 Windows 桌面的**实时同传**工具。典型场景：观看外语视频 / 直播、参加外语语音会议、玩外语游戏时，把听不懂的语音实时转换成能听懂的目标语言语音，并可选显示原文与译文字幕。

与「等录音结束再翻译」的离线工具不同，本项目**以延迟为第一优先级**：允许牺牲部分翻译质量换取更短的响应间隔，也允许在积压时丢弃过期语音段。

## 已确认的核心决策

| 维度 | 决策 |
|------|------|
| 音频来源（MVP） | 系统混音（WASAPI Loopback）与麦克风**二选一**，不可同时采集 |
| 指定进程抓取 | 二期，不进 MVP |
| 优化目标 | **延迟优先**，翻译质量后置 |
| 技术路线 | 三段式：ASR → 翻译 → TTS；端到端语音大模型后置 |
| 语言方向 | 语言对先固定（中→英 / 英→中），自动语种识别后置 |
| 显示与记录 | 原文显示、字幕浮窗、会话记录均为**可配置项** |
| 技术栈 | 不使用 Java；按需求选型，并需保留后续迁移到移动端的可行性 |
| 隐私与安全 | 本期暂不考虑（不展开威胁建模与加密存储） |

决策的完整上下文见 [决策记录](docs/决策记录.md)。

## 技术栈（已确认，见决策记录 D-08～D-11）

| 领域 | 结论 | 理由 |
|------|------|------|
| 运行时 / 语言 | .NET 10 LTS（C#） | .NET 8 已于 2026-11-10 结束支持；.NET 10 支持至 2028-11，Windows 音频互操作成熟，Core 可跨平台编译 |
| UI | Avalonia 12 + CommunityToolkit.Mvvm | 跨平台 XAML，官方推荐 .NET 10；后续可复用同一套 ViewModel 面向移动端 |
| 音频采集 / 播放 | NAudio 3.x（WASAPI Loopback / Capture / WasapiOut） | 系统混音与麦克风采集的标准方案；二期进程抓取走 `AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK`；M0 已用 3.3.0 验证环回采集 |
| ASR | 阿里云百炼 Fun-ASR realtime（备选腾讯云实时语音识别大模型 2.0） | 个人实名可开通、双向流式；与翻译/TTS 同云，MVP 收敛到一套 Key；火山因仅企业可开通已移出（D-12） |
| 翻译 | 阿里云百炼 qwen-mt-flash（降级通用 MT API） | 段级整段返回即首包，成本可忽略 |
| TTS | 阿里云百炼 qwen-audio-3.1-tts-flash（备选腾讯云） | 实时流式，1 元/万字符，中英同音色；模型名按 2026-12-16 实测更正（原快照 `qwen3-tts-flash-realtime` 返回 `InvalidParameter`） |

以上已由决策记录 D-08～D-12 确认；三家供应商已完成真实鉴权调用，单段闭环已跑通（见 [2026-W51 实施记录](docs/实施记录/2026-W51.md)）。依据见 [总架构设计](docs/总架构设计.md) §5 与 [模型与供应商](docs/模型与供应商.md)。

## 目录结构

```
├── README.md                        # 本文件：项目概览与文档入口
├── AGENTS.md                        # 项目级规范导航：入口、构建与测试命令、禁止事项
├── .gitignore
├── docs/                            # 全部正式文档（索引见 docs/README.md）
│   ├── README.md                    #   文档索引与维护约定
│   ├── 需求说明.md                  #   需求规格与验收口径
│   ├── 决策记录.md                  #   已确认决策与技术选型的变更台账
│   ├── 总架构设计.md                #   总体架构、分层、线程模型、延迟预算、技术选型
│   ├── 音频链路设计.md              #   采集、重采样、VAD 切句、播放与回声自激
│   ├── 翻译流水线设计.md            #   ASR → MT → TTS 的流式编排、排队与丢弃策略
│   ├── 模型与供应商.md              #   模型/服务供应商选型、配置、降级与限流
│   ├── 界面交互设计.md              #   主窗口、字幕浮窗、设置页、热键与托盘
│   ├── 开发规范.md                  #   工程约定、命名、日志与错误处理规则
│   ├── 测试策略.md                  #   测试分层、模拟边界与验收取证方式
│   ├── roadmap.md                   #   里程碑、验收标准、风险登记与未决问题
│   ├── 问题复盘与预防.md            #   已发生问题的根因与预防措施
│   └── 实施记录/                    #   按周记录实际改动、验证结果与遗留风险
├── src/                             # 源码
│   ├── VoiceTranslator.Core/        #   跨平台核心：配置、段契约与状态机、供应商客户端、单段处理器
│   └── VoiceTranslator.Desktop/     #   桌面客户端（Avalonia + Windows 音频后端 + 诊断入口）
└── tests/
    └── VoiceTranslator.Core.Tests/  #   核心层单元测试
```

## 当前状态

**M1 单段闭环（进行中）**：段契约（状态机、字段、丢弃原因）已定稿并落 Core；三个供应商客户端接口 + 阿里云实现 + 替身已完成；`--verify-e2e` 可把「一段音频 → 原文 → 译文 → 译文音频 → 播放」一次跑通并打印各阶段耗时，WAV 文件与 TTS 自环音频两种输入均支持。M0 的配置子系统、WASAPI 环回采集与三家真实鉴权仍有效。验证数字与未覆盖项见 [2026-W51 实施记录](docs/实施记录/2026-W51.md)。

进度与里程碑见 [roadmap](docs/roadmap.md)。

## 文档索引

| 文档 | 内容 |
|------|------|
| [docs/README.md](docs/README.md) | 文档索引、阅读顺序与单一维护位置约定 |
| [需求说明](docs/需求说明.md) | 产品目标、功能需求编号、非功能需求、范围外、验收口径 |
| [决策记录](docs/决策记录.md) | 已确认决策的编号、结论、影响与变更方式 |
| [总架构设计](docs/总架构设计.md) | 进程与线程模型、分层、延迟预算、技术选型与移动端迁移 |
| [音频链路设计](docs/音频链路设计.md) | 采集格式、环形缓冲、VAD 切句、播放队列、自播回声抑制 |
| [翻译流水线设计](docs/翻译流水线设计.md) | 三段式编排、流式增量、超时与丢弃、失败降级 |
| [模型与供应商](docs/模型与供应商.md) | ASR/MT/TTS 选型、密钥与配置、限流与降级顺序 |
| [界面交互设计](docs/界面交互设计.md) | 主界面、字幕浮窗、设置项、全局热键与托盘 |
| [开发规范](docs/开发规范.md) | 代码分层约束、命名、日志、错误码与提交约定 |
| [测试策略](docs/测试策略.md) | 测试分层、模拟边界、延迟与资源指标的取证方法 |
| [roadmap](docs/roadmap.md) | 里程碑 M0–M5、验收标准、依赖交接与风险登记 |
| [问题复盘与预防](docs/问题复盘与预防.md) | 问题根因与可执行预防措施 |
| [实施记录](docs/实施记录/README.md) | 按周记录实际改动与验证结果 |
| [迭代一验收取证契约](docs/迭代一验收取证契约.md) | 延迟指标口径裁定（待确认）、FR-701/FR-702 接口与导出字段、验收断言与 WBS |

## 快速开始

环境前置：.NET 10 SDK（本机验证版本 10.0.405）、Windows 10 1809+ / Windows 11。

```powershell
dotnet restore VoiceTranslator.slnx
dotnet build src/VoiceTranslator.Core/VoiceTranslator.Core.csproj -c Release
dotnet test tests/VoiceTranslator.Core.Tests/VoiceTranslator.Core.Tests.csproj -c Release
dotnet build src/VoiceTranslator.Desktop/VoiceTranslator.Desktop.csproj -c Release
```

验证入口（不启动 UI）：

```powershell
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-config
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-live
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-e2e
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-e2e .\sample.wav zh --segments 2
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-asr-timeline
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-provider-timing
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-loopback 5
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-providers
dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-all 5
```

`--verify-e2e` 是 M1 的单段闭环取证入口：不提供 WAV 时用 TTS 合成一句中文作为源音频（自环，仅验证链路），会真实调用三家接口并播放译文；`--segments N` 用于验证 ASR/TTS 连接在段间复用（输出会打印连接次数）。

`--verify-config` 只报告每家密钥「是否配置」与「来自哪一层」，不回显密钥值。密钥读取优先级为**用户配置 > 环境变量 > 仓库 `appsettings.json` > 内置默认**：真实值放 `%APPDATA%\VoiceTranslator\appsettings.Local.json`，或用环境变量 `VT_ASR_API_KEY`、`VT_MT_API_KEY`、`VT_TTS_API_KEY` 兜底。`--verify-providers` 只验证端点可达性，配置密钥后才能做鉴权调用。不带参数运行时启动 Avalonia 主窗口。
