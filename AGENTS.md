# VoiceTranslator

> 本文件只做导航与边界：项目定位、入口在哪、怎么跑、什么不能做。架构、需求与决策细节不放这里。

## 项目定位

VoiceTranslator 是一款 Windows 桌面实时同传工具：截取系统混音、指定应用音源或麦克风输入，经 ASR → 翻译 → TTS 三段式管线实时播出目标语言语音，并支持字幕显示与会话记录，优先保证低延迟。

## 关键目录

- `src/VoiceTranslator.Core`：跨平台核心层，包含配置分层与密钥优先级、段契约与状态机、调度/丢弃/熔断、VAD/环形缓冲/播放队列、三个供应商接口（ASR / 翻译 / TTS）与阿里云实现及替身、日志与文案。
- `src/VoiceTranslator.Desktop`：Windows 桌面宿主，包含 Avalonia 主窗/设置/字幕浮窗、WASAPI 环回与进程级环回采集、播放与 ducking/channelBias、会话装配、`--verify-*` 诊断入口。
- `docs`：需求与决策的单一权威来源，包含需求编号、决策台账、架构/音频/管线设计、测试策略、roadmap、验收清单（逐条标注「已实测取证 / 仅单测覆盖 / 未取证」）。

## 入口

- 文档索引与职责划分：`docs/README.md`
- 需求与验收：`docs/需求说明.md`、`docs/验收清单.md`
- 决策：`docs/决策记录.md`
- 架构与设计：`docs/总架构设计.md`、`docs/音频链路设计.md`、`docs/翻译流水线设计.md`、`docs/模型与供应商.md`
- 工程规范（通用原则、命名与编号、日志、提交、安全底线）：`docs/开发规范.md`
- 测试与实施：`docs/测试策略.md`、`docs/实施记录/README.md`
- 进度、风险与未决问题：`docs/roadmap.md`

## 构建与测试

本机 .NET 10 SDK 装在 `artifacts/dotnet`（不入库），需先设 `DOTNET_ROOT` 并前置到 `PATH`。

```powershell
dotnet restore VoiceTranslator.slnx
dotnet build src/VoiceTranslator.Core/VoiceTranslator.Core.csproj -c Release -t:Rebuild
dotnet test tests/VoiceTranslator.Core.Tests/VoiceTranslator.Core.Tests.csproj -c Release
dotnet build src/VoiceTranslator.Desktop/VoiceTranslator.Desktop.csproj -c Release -t:Rebuild
```

构建结论必须来自 `-t:Rebuild`；命令与取证口径以 `docs/开发规范.md` §8 为准。

## 会话开始先读

1. `docs/README.md` → 2. `docs/roadmap.md`（当前里程碑）→ 3. `docs/开发规范.md` 与本次相关的设计文档、实际代码。

## 边界

- `docs` 中的需求编号（FR/NFR）、决策编号（D-xx）、延迟口径与段契约属于既定基线，未经决策记录登记不要改动。
- `voiceData` 语料、`artifacts`（本地 .NET SDK、发布产物、评测输出）、`appsettings.Local.json` 与真实密钥不入库，也不属于本仓范围。
- 移动端迁移、端到端语音大模型、AEC/虚拟声卡均为已批准后置项，不属于当前里程碑。

## 禁止

- 不提交密钥、令牌与含真实凭据的配置（NFR-08）；日志与提示不回显密钥。
- 不提交 `bin/`、`obj/`、`artifacts/`、`logs/`、`voiceData/`、`appsettings.Local.json`。
- 未经授权不推送远程、不改写历史；默认分支 `main`。
- 不把「计划」写成「已完成」；无证据不算完成，验证数字只写实际跑过的。增量构建的「已成功生成」不算构建通过（P-01）。
- 不改 `docs/` 中 FR/NFR/C/D/R/Q/P 编号口径：先改唯一出处文档，再改引用。
- 只做本次任务需要的改动，不顺手重构无关代码。
