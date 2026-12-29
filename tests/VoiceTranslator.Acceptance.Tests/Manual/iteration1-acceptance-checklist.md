# 迭代一 FR-701 / FR-702 手工验收执行清单

> 依据：`docs/需求说明.md` §3.7 / §4 NFR-02 / §5，`/home/trae/VoiceTranslator/contract/迭代一验收取证契约.md` §3、§4。
> 适用范围：自动用例覆盖不到的「真机 + 真实界面 + 真实会话」部分。
> 执行人：Integrator（独立于实现者）。每条都要留下截图或文件路径，**没有证据不算通过**。
> 自动用例：`dotnet test tests/VoiceTranslator.Acceptance.Tests/VoiceTranslator.Acceptance.Tests.csproj -c Release`。

## 0. 前置条件

| 项 | 要求 | 记录 |
|----|------|------|
| 系统 | Windows 10 2004+ / Windows 11 x64 | 版本号：__________ |
| 构建 | `dotnet build src/VoiceTranslator.Desktop/VoiceTranslator.Desktop.csproj -c Release -t:Rebuild`，0 错误 0 警告 | 提交号：__________ |
| 密钥 | 可用 ASR/翻译/TTS 密钥，或 `--verify-session` 的替身模式（F701 不需要密钥） | 来源：配置文件 / 环境变量 |
| 记录目录 | `%APPDATA%\VoiceTranslator\records\` | 执行前先清空或记下现有文件 |

取证目录建议：`artifacts\acceptance\iteration1\<日期>\`（不入库）。

## 1. FR-701 日志一键打开目录（F701-2～F701-6）

自动用例只覆盖 F701-1（按钮存在、位置、命令绑定、不在主窗口）。以下必须真机执行。

### F701-2 已启用日志时打开实际目录

1. 设置 → 勾选「记录运行日志（排查问题时打开）」→ 保存 → 按提示重启程序。
2. 跑一次 ≥10 秒的会话后停止。
3. 设置 →「高级」→「运行日志」行 → 点「打开日志文件夹」。
4. 记录资源管理器地址栏路径，并与 `--verify-config` 输出中的日志目录逐字比较。

- 期望：资源管理器打开的目录 = `RuntimeLog.LogDirectory`，地址栏路径逐字相同；日志文件存在。
- 证据：资源管理器截图 + `dotnet run --project src/VoiceTranslator.Desktop -c Release -- --verify-config` 输出片段。
- 结论：通过 / 不通过（最小复现步骤：__________）

### F701-3 未启用日志且目录不存在时不得建目录

1. 设置里关闭「记录运行日志」→ 保存 → 重启程序。
2. 手工确认软件目录下不存在 `logs`（`Test-Path .\logs` 应为 `False`）。
3. 打开设置 →「高级」，观察按钮状态；点击一次。
4. 再次 `Test-Path .\logs`。

- 期望：按钮置灰（`IsEnabled=false`），点击无动作、无弹窗；两次 `Test-Path` 都为 `False`（证明「未启用不建目录、不做写探测」）。
- 证据：两次 `Test-Path` 输出 + 按钮置灰截图。
- 结论：通过 / 不通过

### F701-4 软件目录不可写时打开回退目录

1. 把程序放到只读位置（或用受限账号运行），确保软件目录 `logs` 不可写。
2. 启用日志并重启（日志应回退到 `%LOCALAPPDATA%\VoiceTranslator\logs`）。
3. 点「打开日志文件夹」，核对地址栏。

- 期望：打开 `%LOCALAPPDATA%\VoiceTranslator\logs`，与日志首行/`--verify-config` 的目录一致。
- 证据：地址栏截图 + 回退日志首行。
- 结论：通过 / 不通过

### F701-5 运行中删除日志目录后的提示

1. 日志已启用且会话正在运行。
2. 在资源管理器里删除日志目录。
3. 点「打开日志文件夹」。

- 期望：界面提示行显示可读提示（目录已删除或无法访问 + 路径）；会话不中断、状态不变、不弹模态框、进程不退出。
- 证据：提示行截图 + 删除前后会话状态截图。
- 结论：通过 / 不通过

### F701-6 密钥不回显抽查

1. 抽查当日日志文件与 F701-2～5 的所有界面提示文案。
2. 以真实密钥值、密钥首 4 位、末 4 位分别检索日志与截图文字。

- 期望：0 命中（NFR-08）；目录路径本身不含用户名以外的密钥信息。
- 证据：检索命令与输出，例如
  `Select-String -Path .\logs\*.log -Pattern '<密钥>','<密钥前4位>','<密钥后4位>'`
- 结论：通过 / 不通过

## 2. FR-702 按段阶段耗时导出（F702-1/F702-5/F702-8）

F702-2/3/4/6/7/9/10 已由自动用例 + `tools/verify_latency_jsonl.py` 覆盖；以下三条需要真实会话。

### F702-1 会话记录开关开启时同时产出 TSV 与 JSONL

1. 开启「会话记录」，跑一段有字幕的会话并停止。
2. 列出 `%APPDATA%\VoiceTranslator\records\`。
3. 核对两份文件前缀相同。

- 期望：同时出现 `session-<yyyyMMdd-HHmmss>.tsv` 与 `session-<yyyyMMdd-HHmmss>.latency.jsonl`。
- 证据：`Get-ChildItem "$env:APPDATA\VoiceTranslator\records" | Select Name,Length,LastWriteTime` 输出。
- 结论：通过 / 不通过

### F702-5 播报模式下 TTFTA 取首个真正出声的段

1. 开启播报（`audio.output.speak=true`），跑 ≥3 段会话并停止。
2. 用校验脚本重算：
   `python tools\verify_latency_jsonl.py "<records>\session-xxx.latency.jsonl" --json`
3. 对照 JSONL 的 `ttfta.segmentId` 与界面/日志中第一段实际出声的段。

- 期望：每段有 `slEstMs`/`commitToFirstFrameMs`；`ttfta.n=1`，`ttfta.segmentId` 是首个有 `firstPlaybackFrameSubmittedAtMs` 的段。
- 证据：JSON 输出 + 会话顺序截图。
- 结论：通过 / 不通过

### F702-8 关闭会话记录时不产生任何文件

1. 关闭「会话记录」，重启程序（按该开关的生效时机）。
2. 跑一次会话并停止。
3. 对比 `records` 目录文件清单与时间戳。

- 期望：目录不新增任何文件（NFR-06）。
- 证据：执行前后 `Get-ChildItem` 输出。
- 结论：通过 / 不通过

## 3. 真实导出文件复核（F702-10 的实测部分）

对 F702-1 产出的真实文件执行：

```powershell
python tools\verify_latency_jsonl.py "$env:APPDATA\VoiceTranslator\records\session-xxxx.latency.jsonl" `
  --tsv "$env:APPDATA\VoiceTranslator\records\session-xxxx.tsv"
```

- 期望：exit 0；输出含重算的 SL/CF/TL/TTFTA、样本量与丢弃原因分布；`--tsv` 逐段一致。
- 若 exit 1：把 `[ERROR ...]` 行原样贴进缺陷单；先判定是实现违规还是契约缺口（缺字段/缺行为回到 Architect，不自行放宽）。
- 覆盖率 <90% 时：结论必须并列丢弃原因分布，禁止单独引用 P50/P95（用户 2026-12-29 批准）。
- 证据：命令、exit code、完整输出保存到 `artifacts\acceptance\iteration1\<日期>\`。

## 4. 汇总表（执行后填写）

| 编号 | 类型 | 自动/手工 | 结论 | 证据路径 | 备注 |
|------|------|-----------|------|----------|------|
| F701-1 | 入口存在 | 自动 | | dotnet test 输出 | |
| F701-2 | 打开实际目录 | 手工 | | | |
| F701-3 | 未启用不建目录 | 手工 | | | |
| F701-4 | 回退目录 | 手工 | | | |
| F701-5 | 删除目录提示 | 手工 | | | |
| F701-6 | 密钥不回显 | 手工 | | | |
| F702-1 | 双文件产出 | 手工 | | | |
| F702-2 | 三段记录结构 | 自动 | | | |
| F702-3 | 丢弃段 null | 自动 | | | |
| F702-4 | 不播报无 SL | 自动 | | | |
| F702-5 | TTFTA 段正确 | 手工 | | | |
| F702-6 | 样本量三档 | 自动 | | | |
| F702-7 | TSV 同源 | 自动 + 真实文件 | | | |
| F702-8 | 关闭不写盘 | 手工 | | | |
| F702-9 | 独立重算 | 自动 | | | |
| F702-10 | 无密钥/无路径/BOM | 自动 + 真实文件 | | | |

## 5. 判定规则

- 任一 F701/F702 条目「不通过」→ 该项不可发布；阻塞项需 Coder 修复后重跑，不允许用其他证据替代。
- 功能缺失（例如按钮不存在、JSONL 未产出）记「功能未实现」，与「契约缺口/测试问题」分开登记。
- 契约缺口（字段含义、空值、覆盖率分母等无法从契约唯一确定）交 Architect 裁决，不自行改写验收标准。
