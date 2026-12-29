# 迭代一 FR-701 / FR-702 手工验收执行清单

> 依据：`docs/需求说明.md` §3.7 / §4 NFR-02 / §5，`/home/trae/VoiceTranslator/contract/迭代一验收取证契约.md` §3、§4、§10（E-1～E-11 勘误）。
> 适用范围：自动用例覆盖不到的「真机 + 真实界面 + 真实会话」部分；自动用例见
> `tests/VoiceTranslator.Acceptance.Tests/` 与 `tools/verify_latency_jsonl.py`。
> 执行人：Integrator（独立于实现者）。每条都要留下截图或文件路径，**没有证据不算通过**。

## 0. 前置条件（含 §10 勘误约束）

| 项 | 要求 | 记录 |
|----|------|------|
| 系统 | Windows 10 2004+ / Windows 11 x64 | 版本号：__________ |
| 构建 | `dotnet build src/VoiceTranslator.Desktop/VoiceTranslator.Desktop.csproj -c Release -t:Rebuild`，0 错误 0 警告 | 提交号：__________ |
| 密钥 | 可用 ASR/翻译/TTS 密钥，或 `--verify-session` 的替身模式（F701 不需要密钥） | 来源：配置文件 / 环境变量 |
| 记录目录 | `%APPDATA%\VoiceTranslator\records\` | 执行前先清空或记下现有文件 |
| **E-11 写入时机** | JSONL 与 TSV 一样**在会话停止时一次性整份写**；取证会话之间至少间隔 1 秒（E-1 R-3 同秒覆盖） | 遵守：是/否 |
| **E-11 异常退出** | 崩溃、强杀、断电、异常退出 → 本次会话**没有** JSONL（也没有 TSV）；**取证时不得强杀进程** | 遵守：是/否 |

取证目录建议：`artifacts\acceptance\iteration1\<日期>\`（不入库）。

## 1. FR-701 日志一键打开目录（F701-2～F701-6）

自动用例覆盖：F701-1（按钮/文案/命令/位置/不在主窗口，3 条）与 E-7 的 `FindExistingDirectory`
用例 A～F（6 条，未实现前报「未实现（E-7/W4）」）。以下必须真机执行。

### F701-2 已启用日志时打开实际目录

1. 设置 → 勾选「记录运行日志（排查问题时打开）」→ 保存 → 按提示重启程序。
2. 跑一次 ≥10 秒的会话后停止。
3. 设置 →「高级」→「运行日志」行 → 点「打开日志文件夹」。
4. 记录资源管理器地址栏路径，并与 `--verify-config` 输出中的日志目录逐字比较。

- 期望：资源管理器打开的目录 = `RuntimeLog.LogDirectory`，地址栏路径逐字相同；日志文件存在。
- 证据：资源管理器截图 + `--verify-config` 输出片段。
- 结论：通过 / 不通过（最小复现步骤：__________）

### F701-3 未启用日志且目录不存在时不得建目录

1. 设置里关闭「记录运行日志」→ 保存 → 重启程序。
2. 确认软件目录下不存在 `logs`（`Test-Path .\logs` 应为 `False`）。
3. 打开设置 →「高级」，观察按钮状态；点击一次。
4. 再次 `Test-Path .\logs`。

- 期望：按钮置灰（`IsEnabled=false`），点击无动作、无弹窗；两次 `Test-Path` 都为 `False`。
- 编译期保证：E-7 用例 A（两目录都不存在 → 返回 null 且不创建）必须同时为绿（§10.8）。
- 证据：两次 `Test-Path` 输出 + 按钮置灰截图 + `dotnet test --filter E7_A` 结果。
- 结论：通过 / 不通过

### F701-4 软件目录不可写时打开回退目录

1. 把程序放到只读位置（或用受限账号运行），确保软件目录 `logs` 不可写。
2. 启用日志并重启（日志应回退到 `%LOCALAPPDATA%\VoiceTranslator\logs`）。
3. 点「打开日志文件夹」，核对地址栏。

- 期望：打开 `%LOCALAPPDATA%\VoiceTranslator\logs`，与日志首行/`--verify-config` 的目录一致。
- 编译期保证：E-7 用例 C/F（仅 fallback 存在、与 Resolve 一致）必须为绿；「只读目录」的真机模拟仍属未取证项，不得用 Linux 目录权限代替（§10.8）。
- 证据：地址栏截图 + 回退日志首行 + `dotnet test --filter E7_C|E7_F` 结果。
- 结论：通过 / 不通过

### F701-5 运行中删除日志目录后的提示

1. 日志已启用且会话正在运行。
2. 在资源管理器里删除日志目录。
3. 点「打开日志文件夹」。

- 期望：界面提示行显示可读提示（目录已删除或无法访问 + 路径）；会话不中断、状态不变、不弹模态框、进程不退出（状态 2）。
- 证据：提示行截图 + 删除前后会话状态截图。
- 结论：通过 / 不通过

### F701-6 密钥不回显抽查

1. 抽查当日日志文件与 F701-2～5 的所有界面提示文案。
2. 以真实密钥值、密钥首 4 位、末 4 位分别检索日志与截图文字。

- 期望：0 命中（NFR-08）；目录路径本身不含密钥。
- 证据：检索命令与输出，例如
  `Select-String -Path .\logs\*.log -Pattern '<密钥>','<密钥前4位>','<密钥后4位>'`
- 结论：通过 / 不通过

## 2. FR-702 按段阶段耗时导出（F702-1/F702-5/F702-8）

F702-2/3/4/6/7/9/10 已由自动用例 + `tools/verify_latency_jsonl.py` 覆盖；以下三条需要真实会话。

### F702-1 会话记录开关开启时同时产出 TSV 与 JSONL（E-1 + E-11）

1. 开启「会话记录」，跑一段有字幕的会话并停止（**正常停止，不强杀**）。
2. 列出 `%APPDATA%\VoiceTranslator\records\`。
3. 按 E-1 R-1 手工核对配对：`sessionId`（JSONL 首行）= `session-<yyyyMMdd-HHmmss>-<pid>`，
   两个文件名 = `session-<yyyyMMdd-HHmmss>.tsv` / `.latency.jsonl`（去掉 `-<pid>`）。
4. 核对 `sessionId` 以文件名 stem + `-` 开头且剩余为纯数字（E-1 R-2）。

- 期望：停止后同时出现 `.tsv` 与 `.latency.jsonl`，前缀相同且满足 R-1/R-2；停止前目录里没有这两个文件（E-11）。
- 证据：停止前/后 `Get-ChildItem` 输出 + 两份文件首行。
- 结论：通过 / 不通过

### F702-5 播报模式下 TTFTA 取首个真正出声的段

1. 开启播报（`audio.output.speak=true`），跑 ≥3 段会话并停止。
2. 用校验脚本重算：
   `python tools\verify_latency_jsonl.py "<records>\session-xxx.latency.jsonl" --json`
3. 对照 `recomputed.ttfta.segmentId` 与界面/日志中第一段实际出声的段。

- 期望：`metrics.ttfta.n=1`、`segmentId` 是首个有 `firstPlaybackFrameSubmittedAtMs` 的段；`per-segment` 有 `slEstMs`/`commitToFirstFrameMs`。
- 证据：JSON 输出 + 会话顺序截图。
- 结论：通过 / 不通过

### F702-8 关闭会话记录时不产生任何文件

1. 关闭「会话记录」，重启程序（按该开关的生效时机）。
2. 跑一次会话并正常停止。
3. 对比 `records` 目录文件清单与时间戳。

- 期望：目录不新增任何文件（NFR-06）。
- 证据：执行前后 `Get-ChildItem` 输出。
- 结论：通过 / 不通过

## 3. 真实导出文件复核（§10 结构 + F702-10 实测）

对 F702-1 产出的真实文件执行：

```powershell
python tools\verify_latency_jsonl.py "$env:APPDATA\VoiceTranslator\records\session-xxxx.latency.jsonl" `
  --tsv "$env:APPDATA\VoiceTranslator\records\session-xxxx.tsv"
```

- 期望：exit 0；输出含 8 个指标的重算值、7 个段级覆盖率、丢弃原因分布；`--tsv` 逐段一致。
- 逐项核对 §10：
  - E-1：文件名 = sessionId 去 `-<pid>`；脚本报 `E-FILENAME`/`E-SESSION-ID` 即不通过。
  - E-2：9 个派生字段都在（值可为 null）；`slEstMs=null` 时 `over4s` 必须是 null。
  - E-3：`verdict.cf` 必须是 `not-adjudicated`（无论 n）；`sl` 在 n<30 时 `insufficient-samples`；`ttfta` 未满 100 会话时 `insufficient-samples`。
  - E-4/C-1～C-3：`sampleCoverage.*.submitted` = `submittedSegments`，且 `ratio = sample/submitted`；
    - C-1：有丢弃段且可产样指标 ratio<0.9 → 必须并列非空 `dropBreakdown`；
    - C-2：模式不可产样的指标（不播报：`sl/cf/ttsFirstPacket/playStart`）缺样本不算缺陷，不判 FAIL；
    - C-3：无丢弃段、本模式可产样、ratio<0.9 → **数据完整性缺陷，F702 判 FAIL**，报告 `[C-3][FAIL]` 单列（典型：Completed 段缺播放打点，覆盖率看起来 100%）。
  - E-5：`config.ducking` ∈ `off/duck/mute`。
  - E-6：n=0 的 `p50/p95/min/max` 为 null（不是 0）；n>0 的 0ms 是合法测量值。
  - E-8：`pcmEndBasis` 与 `forcedTruncation` 满足不变式（5 种来源）。
  - E-9：`echoStrategy` 只在 `EchoSuppressed` 段非空，取值 `PlaybackWindow`/`TextSimilarity`。
  - E-10：summary 只有 `metrics` 八键结构；不得出现 `slEst`/`commitToFirstFrame`/`tlEst`/`stages`/旧 `thresholdProfile` 扁平键。
  - E-11：文件在停止后才出现；崩溃/强杀会话没有文件属预期，不得拿别的会话替代。
- 若 exit 1：把 `[ERROR ...]` 行原样贴进缺陷单；先判定是实现违规还是契约缺口（缺字段/缺行为回到 Architect，不自行放宽）。
- 证据：命令、exit code、完整输出保存到 `artifacts\acceptance\iteration1\<日期>\`。

## 4. 汇总表（执行后填写）

| 编号 | 类型 | 自动/手工 | 结论 | 证据路径 | 备注 |
|------|------|-----------|------|----------|------|
| F701-1 | 入口存在/命令 | 自动 | | dotnet test 输出 | 3 条 |
| E-7 | FindExistingDirectory A～F | 自动 | | dotnet test 输出 | 6 条（W4 未实现前红） |
| F701-2 | 打开实际目录 | 手工 | | | |
| F701-3 | 未启用不建目录 | 手工 + E-7 A | | | |
| F701-4 | 回退目录 | 手工 + E-7 C/F | | | |
| F701-5 | 删除目录提示 | 手工 | | | |
| F701-6 | 密钥不回显 | 手工 | | | |
| F702-1 | 双文件产出 + E-1 配对 + E-11 停止写 | 手工 | | | |
| F702-2 | 三段记录结构 + E-1 | 自动 | | | |
| F702-3 | 丢弃段 null | 自动 | | | |
| F702-4 | 不播报无 SL + E-6 null | 自动 | | | |
| F702-5 | TTFTA 段正确 | 手工 | | | |
| F702-6 | 样本量三档 + E-3 真值表 | 自动 | | | |
| F702-7 | TSV 同源 | 自动 + 真实文件 | | | |
| F702-8 | 关闭不写盘 | 手工 | | | |
| F702-9 | 独立重算 + E-2 派生必出 | 自动 | | | |
| F702-10 | 无密钥/无路径/BOM | 自动 + 真实文件 | | | |
| E-5 | ducking 三值 | 自动 | | | |
| E-8 | AudioOrigin→pcmEndBasis | 自动（数据层 + 只读字段探针） | | | |
| E-9 | echoStrategy 仅回声段 | 自动（数据层 + 只读字段探针） | | | |
| E-10 | metrics 八键结构/迁移 | 自动 | | | |
| C-1 | 有丢弃 + 低覆盖须并列原因 | 自动 | | | |
| C-2 | 模式不可产样不算缺陷 | 自动 | | | |
| C-3 | 无丢弃却缺打点 → FAIL 单列 | 自动 | | | 需真实会话再复核 |

## 5. 判定规则

- 任一 F701/F702 条目「不通过」→ 该项不可发布；阻塞项需 Coder 修复后重跑，不允许用其他证据替代。
- 功能缺失（例如按钮不存在、JSONL 未产出、类型/API 未实现）记「功能未实现」，与「契约缺口/测试问题」分开登记。
- 契约缺口（字段含义、空值、覆盖率分母等无法从契约唯一确定）交 Architect 裁决，不自行改写验收标准。
- 覆盖率 <90% 时，结论必须并列丢弃原因分布，禁止单独引用 P50/P95（D-19/E-4）。
