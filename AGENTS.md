# VoiceTranslator

> 本文件只做导航：入口在哪、怎么跑、什么不能做。架构、需求与决策细节不放这里。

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

## 禁止

- 不提交密钥、令牌与含真实凭据的配置（NFR-08）；日志与提示不回显密钥。
- 不提交 `bin/`、`obj/`、`artifacts/`、`logs/`、`voiceData/`、`appsettings.Local.json`。
- 未经授权不推送远程、不改写历史；默认分支 `main`。
- 不把「计划」写成「已完成」；无证据不算完成，验证数字只写实际跑过的。增量构建的「已成功生成」不算构建通过（P-01）。
- 不改 `docs/` 中 FR/NFR/C/D/R/Q/P 编号口径：先改唯一出处文档，再改引用。
- 只做本次任务需要的改动，不顺手重构无关代码。
