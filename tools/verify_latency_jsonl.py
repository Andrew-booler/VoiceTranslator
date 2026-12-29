#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""FR-702 延迟 JSONL 取证文件的独立校验与重算脚本。

依据（全部来自契约，不含实现代码）：
  * §4.3/§4.4/§4.5：记录结构、字段语义、派生公式；
  * §2.4/§2.5：样本量、覆盖率、最近秩分位；
  * §10 E-1～E-11（2026-12-29 勘误）：文件名/sessionId 规则、派生字段必出、
    verdict 真值表、sampleCoverage 分母与 ratio、ducking 三值、n=0 取值、
    AudioOrigin→pcmEndBasis 映射、echoStrategy、metrics 八键结构、停止时整份写；
  * §10.4 C-1～C-3（E-4 收窄）：C-1 有丢弃段须并列原因；C-2 模式不可产样不算缺陷；
    C-3 无丢弃却缺打点 → 数据完整性缺陷，F702 判 FAIL 并单列。

文件里的派生字段与 summary 全部被忽略，指标一律由原始打点重算，因此可用于独立复核实现。

用法：
    python3 tools/verify_latency_jsonl.py <session-*.latency.jsonl> [--tsv <session-*.tsv>] [--json]

退出码：0 通过（可有 warning）；1 契约违规（error）；2 读取/用法错误。
"""

from __future__ import annotations

import argparse
import json
import math
import re
import sys
from pathlib import Path
from typing import Any

SCHEMA_VERSION = 1

PCM_END_BASIS = {
    "server-sentence-end",
    "forced-truncation",
    "stop-flush",
    "split-share",
    "local-vad",
}

# E-8：forcedTruncation == (AudioOrigin != LocalVad && != ServerSentenceEnd)
FORCED_BASES = {"forced-truncation", "stop-flush", "split-share"}

DROP_REASONS = {
    "EmptyText",
    "RecognitionFailed",
    "EchoSuppressed",
    "TranslationFailed",
    "SynthesisFailed",
    "PlaybackBacklog",
    "ChannelBacklog",
    "StagePaused",
    "SessionStopped",
}

ECHO_STRATEGIES = {"PlaybackWindow", "TextSimilarity"}

DUCKING_VALUES = {"off", "duck", "mute"}

SESSION_FIELDS = [
    "type",
    "schema",
    "sessionId",
    "startedAt",
    "clock",
    "clockOrigin",
    "app",
    "inputSource",
    "captureDevice",
    "language",
    "config",
]

# E-2：9 个派生字段全部是段记录的必出键（值可为 null）。
SEGMENT_FIELDS = [
    "type",
    "sessionId",
    "segmentId",
    "state",
    "dropReason",
    "dropDetail",
    "forcedTruncation",
    "pcmStartMs",
    "pcmEndMs",
    "pcmEndBasis",
    "commitTriggeredAtMs",
    "recognitionStartedAtMs",
    "recognitionCompletedAtMs",
    "translationStartedAtMs",
    "translationCompletedAtMs",
    "synthesisStartedAtMs",
    "synthesisFirstFrameAtMs",
    "firstPlaybackFrameSubmittedAtMs",
    "endedAtMs",
    "sourceText",
    "translatedText",
    "echoStrategy",
    "durationMs",
    "slEstMs",
    "commitToFirstFrameMs",
    "tlEstMs",
    "asrFinalizeMs",
    "mtMs",
    "ttsFirstPacketMs",
    "playStartMs",
    "totalMs",
    "over4s",
]

DERIVED = {
    "slEstMs": ("firstPlaybackFrameSubmittedAtMs", "pcmEndMs"),
    "commitToFirstFrameMs": ("firstPlaybackFrameSubmittedAtMs", "commitTriggeredAtMs"),
    "tlEstMs": ("translationCompletedAtMs", "pcmEndMs"),
    "asrFinalizeMs": ("recognitionCompletedAtMs", "pcmEndMs"),
    "mtMs": ("translationCompletedAtMs", "translationStartedAtMs"),
    "ttsFirstPacketMs": ("synthesisFirstFrameAtMs", "translationCompletedAtMs"),
    "playStartMs": ("firstPlaybackFrameSubmittedAtMs", "synthesisFirstFrameAtMs"),
    "totalMs": ("endedAtMs", "pcmStartMs"),
}

# E-10：固定 8 个指标键；sampleCoverage 只覆盖 7 个段级指标。
METRIC_KEYS = ("sl", "cf", "tl", "ttfta", "mt", "ttsFirstPacket", "playStart", "asrFinalize")
SEGMENT_METRICS = ("sl", "cf", "tl", "mt", "ttsFirstPacket", "playStart", "asrFinalize")
STAT_METRICS = ("sl", "cf", "tl")
STAGE_METRICS = ("mt", "ttsFirstPacket", "playStart", "asrFinalize")
LEGACY_SUMMARY_KEYS = {"slEst", "commitToFirstFrame", "tlEst", "stages", "ttfta", "ttl"}
LEGACY_COVERAGE_KEYS = {"ttl"}

SUMMARY_ORDER = [
    "type",
    "submittedSegments",
    "completedSegments",
    "droppedSegments",
    "dropBreakdown",
    "metrics",
    "sampleCoverage",
    "sufficiency",
    "thresholdProfile",
    "verdict",
]

# E-3：本期门槛（NFR-02 / D-19）；其余指标本期无门槛。
THRESHOLDS = {
    "sl": {"p50ms": 1500, "p95ms": 2500},
    "ttfta": {"p50ms": 3000, "p95ms": 5000},
}
THRESHOLD_PROFILE_ID = "D-19-v1"

SUFFICIENCY_STATES = {"acceptance", "descriptive", "insufficient"}
VERDICT_STATES = {"pass", "fail", "insufficient-samples", "not-adjudicated"}
MIN_P50_SAMPLES = 30
MIN_ACCEPTANCE_SAMPLES = 100
COVERAGE_ALERT = 0.90

# C-2：两种模式都能产样的段级指标；其余 4 个需要 firstPlaybackFrameSubmittedAtMs（仅播报模式）。
PRODUCIBLE_BOTH = {"tl", "mt", "asrFinalize"}


def producible_in_mode(key: str, speak: bool) -> bool:
    return speak or key in PRODUCIBLE_BOTH

SESSION_ID_RE = re.compile(r"^session-\d{8}-\d{6}-\d+$")
STEM_RE = re.compile(r"^session-\d{8}-\d{6}$")
STARTED_AT_RE = re.compile(
    r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$"
)
INPUT_SOURCE_RE = re.compile(r"^(system-loopback|microphone|app:.+)$")

SECRET_KEY_RE = re.compile(
    r"(apikey|api_key|secret|token|password|accesskey|authorization|bearer)", re.IGNORECASE
)
SECRET_VALUE_RES = [
    re.compile(r"sk-[A-Za-z0-9]{16,}"),
    re.compile(r"LTAI[0-9A-Za-z]{12,}"),
    re.compile(r"AKID[0-9A-Za-z]{12,}"),
]
USER_PATH_RES = [
    re.compile(r"[A-Za-z]:\\{1,2}Users\\{1,2}"),
    re.compile(r"[A-Za-z]:\\{1,2}Documents and Settings\\{1,2}"),
    re.compile(r"%USERPROFILE%", re.IGNORECASE),
    re.compile(r"/(?:home|Users)/[^\s\"\\/]+/"),
]


class Report:
    def __init__(self) -> None:
        self.errors: list[dict[str, str]] = []
        self.warnings: list[dict[str, str]] = []

    def error(self, code: str, message: str) -> None:
        self.errors.append({"code": code, "message": message})

    def warn(self, code: str, message: str) -> None:
        self.warnings.append({"code": code, "message": message})

    @property
    def ok(self) -> bool:
        return not self.errors


def is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def is_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def percentile_nearest_rank(values: list[int], p: float) -> int:
    ordered = sorted(values)
    return ordered[max(0, math.ceil(p * len(ordered)) - 1)]


def summarize(values: list[int], include_over4s: bool = False) -> dict[str, Any]:
    if not values:
        result: dict[str, Any] = {
            "n": 0,
            "p50ms": None,
            "p95ms": None,
            "minMs": None,
            "maxMs": None,
        }
        if include_over4s:
            result["over4s"] = 0
        return result
    result = {
        "n": len(values),
        "p50ms": percentile_nearest_rank(values, 0.5),
        "p95ms": percentile_nearest_rank(values, 0.95),
        "minMs": min(values),
        "maxMs": max(values),
    }
    if include_over4s:
        result["over4s"] = sum(1 for value in values if value > 4000)
    return result


def expected_sufficiency(n: int) -> str:
    if n >= MIN_ACCEPTANCE_SAMPLES:
        return "acceptance"
    if n >= MIN_P50_SAMPLES:
        return "descriptive"
    return "insufficient"


def load_lines(path: Path, report: Report) -> list[dict[str, Any]] | None:
    try:
        raw = path.read_bytes()
    except OSError as exc:
        report.error("E-IO", f"无法读取文件：{exc}")
        return None

    if raw.startswith(b"\xef\xbb\xbf"):
        report.error("E-BOM", "文件带 UTF-8 BOM；契约 §4.4.5 要求 UTF-8 无 BOM")
    if b"\r" in raw:
        report.error("E-CRLF", "文件含 CR；契约 §4.4.5 要求 LF 换行")
    if raw and not raw.endswith(b"\n"):
        report.warn("W-NO-EOL", "文件末尾没有 LF；末行可能被截断")

    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        report.error("E-ENCODING", f"不是合法 UTF-8：{exc}")
        return None

    lines = text.split("\n")
    if lines and lines[-1] == "":
        lines = lines[:-1]

    records: list[dict[str, Any]] = []
    for number, line in enumerate(lines, start=1):
        if line.strip() == "":
            report.error("E-EMPTY-LINE", f"第 {number} 行为空行；JSONL 每行必须是一条记录")
            continue
        try:
            record = json.loads(line)
        except json.JSONDecodeError as exc:
            report.error("E-JSON", f"第 {number} 行不是合法 JSON：{exc}")
            continue
        if not isinstance(record, dict):
            report.error("E-JSON", f"第 {number} 行不是 JSON 对象")
            continue
        records.append(record)
    return records


def check_field_order(record: dict[str, Any], expected: list[str], where: str, report: Report) -> None:
    index_of = {key: i for i, key in enumerate(expected)}
    last = -1
    for key in record:
        if key not in index_of:
            continue
        if index_of[key] < last:
            report.error("E-ORDER", f"{where} 字段顺序与契约不一致：{key}")
            return
        last = index_of[key]


def check_keys(record: dict[str, Any], required: list[str], where: str, report: Report) -> None:
    missing = [key for key in required if key not in record]
    if missing:
        report.error("E-FIELD", f"{where} 缺少字段：{', '.join(missing)}")


def scan_text(text: str, where: str, report: Report) -> None:
    for pattern in SECRET_VALUE_RES:
        if pattern.search(text):
            report.error("E-SECRET", f"{where} 疑似包含密钥值（匹配 {pattern.pattern}）")
    for pattern in USER_PATH_RES:
        if pattern.search(text):
            report.error("E-PATH", f"{where} 包含用户绝对路径（匹配 {pattern.pattern}）")


def walk_values(value: Any, where: str, report: Report) -> None:
    if isinstance(value, dict):
        for key, child in value.items():
            if SECRET_KEY_RE.search(str(key)):
                report.error("E-SECRET", f"{where} 出现疑似密钥字段名：{key}")
            walk_values(child, f"{where}.{key}", report)
    elif isinstance(value, list):
        for index, child in enumerate(value):
            walk_values(child, f"{where}[{index}]", report)
    elif isinstance(value, str):
        scan_text(value, where, report)


def check_session(record: dict[str, Any], report: Report) -> str | None:
    check_keys(record, SESSION_FIELDS, "session", report)
    check_field_order(record, SESSION_FIELDS, "session", report)

    if record.get("type") != "session":
        report.error("E-SESSION", 'session 行 type 必须为 "session"')
    if record.get("schema") != SCHEMA_VERSION:
        report.error(
            "E-SCHEMA",
            f"schema 必须为 {SCHEMA_VERSION}（删改字段才升版本），实际 {record.get('schema')!r}",
        )

    session_id = record.get("sessionId")
    if not isinstance(session_id, str) or not SESSION_ID_RE.match(session_id):
        report.error(
            "E-SESSION-ID", f"sessionId 必须为 session-<yyyyMMdd-HHmmss>-<pid>：{session_id!r}"
        )

    started_at = record.get("startedAt")
    if not isinstance(started_at, str) or not STARTED_AT_RE.match(started_at):
        report.error("E-STARTED-AT", f"startedAt 必须为带偏移的 ISO 8601：{started_at!r}")
    if record.get("clock") != "session-monotonic":
        report.error("E-CLOCK", f'clock 必须为 "session-monotonic"，实际 {record.get("clock")!r}')
    if record.get("clockOrigin") != "capture-start":
        report.error("E-CLOCK", f'clockOrigin 必须为 "capture-start"，实际 {record.get("clockOrigin")!r}')

    app = record.get("app")
    if not isinstance(app, dict):
        report.error("E-APP", "app 必须是对象")
    else:
        for key in ("version", "os", "arch"):
            if not isinstance(app.get(key), str) or not app.get(key):
                report.error("E-APP", f"app.{key} 必须是非空字符串")

    input_source = record.get("inputSource")
    if not isinstance(input_source, str) or not INPUT_SOURCE_RE.match(input_source):
        report.error(
            "E-INPUT",
            f"inputSource 必须是 system-loopback / microphone / app:<进程名>，实际 {input_source!r}",
        )
    if not isinstance(record.get("captureDevice"), str):
        report.error("E-CAPTURE", "captureDevice 必须是字符串")

    language = record.get("language")
    if not isinstance(language, dict) or not isinstance(language.get("source"), str) or not isinstance(
        language.get("target"), str
    ):
        report.error("E-LANGUAGE", "language 必须是 {source, target} 且为字符串")

    config = record.get("config")
    if not isinstance(config, dict):
        report.error("E-CONFIG", "config 必须是对象")
    else:
        if not isinstance(config.get("speak"), bool):
            report.error("E-CONFIG", "config.speak 必须是 bool")
        if not is_int(config.get("maxSentenceSilenceMs")) or config["maxSentenceSilenceMs"] < 0:
            report.error("E-CONFIG", "config.maxSentenceSilenceMs 必须是非负整数")
        if not is_number(config.get("maxUtteranceSeconds")) or config["maxUtteranceSeconds"] <= 0:
            report.error("E-CONFIG", "config.maxUtteranceSeconds 必须是正数")
        if not is_int(config.get("ttsConcurrency")) or config["ttsConcurrency"] < 1:
            report.error("E-CONFIG", "config.ttsConcurrency 必须是正整数")
        if not isinstance(config.get("echoSuppression"), bool):
            report.error("E-CONFIG", "config.echoSuppression 必须是 bool")
        # E-5：ducking 固定 string，三值域，导出校验回退后的生效值。
        if config.get("ducking") not in DUCKING_VALUES:
            report.error(
                "E-CONFIG",
                f"config.ducking 必须是 {sorted(DUCKING_VALUES)} 之一（string），实际 {config.get('ducking')!r}",
            )
        model = config.get("model")
        if not isinstance(model, dict):
            report.error("E-CONFIG", "config.model 必须是对象")
        else:
            for key in ("asr", "mt", "tts"):
                if not isinstance(model.get(key), str) or not model.get(key):
                    report.error("E-CONFIG", f"config.model.{key} 必须是非空字符串")

    walk_values(record, "session", report)
    return session_id if isinstance(session_id, str) else None


def check_segment(
    record: dict[str, Any], session_id: str | None, index: int, report: Report
) -> dict[str, Any]:
    where = f"segment[{index}]"
    check_keys(record, SEGMENT_FIELDS, where, report)
    check_field_order(record, SEGMENT_FIELDS, where, report)

    if record.get("type") != "segment":
        report.error("E-SEGMENT", f'{where} type 必须为 "segment"')
    if session_id is not None and record.get("sessionId") != session_id:
        report.error("E-SESSION-ID", f"{where} sessionId 与 session 行不一致")

    segment_id = record.get("segmentId")
    if not isinstance(segment_id, str) or not re.match(r"^[A-Za-z][A-Za-z0-9_-]*\d+$", segment_id):
        report.error("E-SEGMENT-ID", f"{where} segmentId 非法：{segment_id!r}")

    state = record.get("state")
    if state not in {"completed", "dropped"}:
        report.error("E-STATE", f'{where} state 必须是 "completed" 或 "dropped"，实际 {state!r}')

    drop_reason = record.get("dropReason")
    if state == "dropped":
        if not isinstance(drop_reason, str):
            report.error("E-DROPREASON", f"{where} 丢弃段 dropReason 必须非空")
        elif drop_reason not in DROP_REASONS:
            report.error("E-DROPREASON", f"{where} dropReason 不在枚举取值域：{drop_reason}")
    elif drop_reason is not None:
        report.error("E-DROPREASON", f"{where} 非丢弃段 dropReason 必须为 null")

    if record.get("dropDetail") is not None and not isinstance(record.get("dropDetail"), str):
        report.error("E-DROPDETAIL", f"{where} dropDetail 必须是字符串或 null")

    if not isinstance(record.get("forcedTruncation"), bool):
        report.error("E-TRUNCATION", f"{where} forcedTruncation 必须是 bool")

    pcm_start = record.get("pcmStartMs")
    pcm_end = record.get("pcmEndMs")
    if not is_int(pcm_start) or pcm_start < 0:
        report.error("E-PCM", f"{where} pcmStartMs 必须是非负整数")
    if not is_int(pcm_end) or pcm_end < 0:
        report.error("E-PCM", f"{where} pcmEndMs 必须是非负整数")
    if is_int(pcm_start) and is_int(pcm_end) and pcm_end < pcm_start:
        report.error("E-PCM", f"{where} pcmEndMs 小于 pcmStartMs")

    # E-8：pcmEndBasis 与 forcedTruncation 的不变式（来源字段的唯一映射）。
    basis = record.get("pcmEndBasis")
    if basis not in PCM_END_BASIS:
        report.error(
            "E-BASIS",
            f"{where} pcmEndBasis 不在取值域 {sorted(PCM_END_BASIS)}：{basis!r}",
        )
    elif isinstance(record.get("forcedTruncation"), bool):
        expected_forced = basis in FORCED_BASES
        if record["forcedTruncation"] != expected_forced:
            report.error(
                "E-ORIGIN",
                f"{where} forcedTruncation 应等于 (pcmEndBasis∈{sorted(FORCED_BASES)})="
                f"{expected_forced}，实际 {record['forcedTruncation']}（E-8 不变式）",
            )

    duration = record.get("durationMs")
    if not is_int(duration):
        report.error("E-DURATION", f"{where} durationMs 必须是非负整数")
    elif is_int(pcm_start) and is_int(pcm_end) and duration != pcm_end - pcm_start:
        report.error(
            "E-DURATION",
            f"{where} durationMs 应等于 {pcm_end - pcm_start}，实际 {duration}",
        )

    nullable_time_fields = [
        "commitTriggeredAtMs",
        "recognitionStartedAtMs",
        "recognitionCompletedAtMs",
        "translationStartedAtMs",
        "translationCompletedAtMs",
        "synthesisStartedAtMs",
        "synthesisFirstFrameAtMs",
        "firstPlaybackFrameSubmittedAtMs",
        "endedAtMs",
    ]
    for key in nullable_time_fields:
        value = record.get(key)
        if value is None:
            continue
        if not is_int(value) or value < 0:
            report.error("E-TIME", f"{where} {key} 必须是非负整数或 null")
            continue
        if value == 0:
            report.error(
                "E-NULL-ZERO",
                f"{where} {key}=0；契约 §4.4.2 规定缺失打点必须 null（0 只允许首单元 pcmStartMs）",
            )

    for key in ("sourceText", "translatedText"):
        value = record.get(key)
        if value is not None and not isinstance(value, str):
            report.error("E-TEXT", f"{where} {key} 必须是字符串或 null")

    # E-9：echoStrategy 仅 EchoSuppressed 丢弃时非空，其余恒 null。
    echo = record.get("echoStrategy")
    is_echo_drop = state == "dropped" and drop_reason == "EchoSuppressed"
    if is_echo_drop:
        if echo not in ECHO_STRATEGIES:
            report.error(
                "E-ECHO",
                f"{where} EchoSuppressed 段的 echoStrategy 必须是 {sorted(ECHO_STRATEGIES)} 之一，实际 {echo!r}",
            )
    elif echo is not None:
        report.error(
            "E-ECHO", f"{where} 非 EchoSuppressed 段的 echoStrategy 必须为 null，实际 {echo!r}"
        )

    if state == "completed":
        for key in (
            "recognitionStartedAtMs",
            "recognitionCompletedAtMs",
            "translationStartedAtMs",
            "translationCompletedAtMs",
        ):
            if record.get(key) is None:
                report.error("E-COMPLETED", f"{where} 完成段缺少打点 {key}")

    check_stage_order(record, where, report)
    check_derived(record, where, report)
    walk_values(record, where, report)
    return record


def check_stage_order(record: dict[str, Any], where: str, report: Report) -> None:
    order = [
        "recognitionStartedAtMs",
        "recognitionCompletedAtMs",
        "translationStartedAtMs",
        "translationCompletedAtMs",
        "synthesisStartedAtMs",
        "synthesisFirstFrameAtMs",
        "firstPlaybackFrameSubmittedAtMs",
        "endedAtMs",
    ]
    previous: tuple[str, int] | None = None
    for key in order:
        value = record.get(key)
        if not is_int(value):
            continue
        if previous is not None and value < previous[1]:
            report.error(
                "E-STAGE-ORDER",
                f"{where} 阶段打点倒序：{key}={value} 早于 {previous[0]}={previous[1]}",
            )
        previous = (key, value)


def check_derived(record: dict[str, Any], where: str, report: Report) -> None:
    for derived, (left, right) in DERIVED.items():
        if derived not in record:
            continue  # 缺键由 check_keys 报 E-FIELD（E-2）
        left_value = record.get(left)
        right_value = record.get(right)
        if is_int(left_value) and is_int(right_value):
            expected = left_value - right_value
            actual = record.get(derived)
            if not is_int(actual):
                report.error("E-DERIVED", f"{where} {derived} 应为 {expected}，实际 {actual!r}")
            elif actual != expected:
                report.error(
                    "E-DERIVED",
                    f"{where} {derived} 应为 {expected}，实际 {actual}（疑似写死或算错）",
                )
        elif record.get(derived) is not None:
            report.error(
                "E-DERIVED",
                f"{where} {derived} 在原始打点缺失时必须为 null，实际 {record.get(derived)!r}",
            )

    # E-2/E-6：段级 over4s 是 bool?；slEstMs 为 null 时必须 null，不用 false 冒充。
    sl = record.get("slEstMs")
    over = record.get("over4s")
    if sl is None:
        if over is not None:
            report.error(
                "E-OVER4S", f"{where} slEstMs=null 时 over4s 必须为 null，实际 {over!r}（E-2）"
            )
    elif not isinstance(over, bool):
        report.error("E-OVER4S", f"{where} over4s 必须是 bool，实际 {over!r}")
    elif over != (sl > 4000):
        report.error("E-OVER4S", f"{where} over4s 应为 {sl > 4000}，实际 {over}")


def natural_key(segment_id: str) -> tuple[int, str]:
    match = re.search(r"(\d+)$", segment_id or "")
    return (int(match.group(1)), segment_id) if match else (-1, segment_id or "")


def expected_verdict(
    key: str, n: int, threshold: Any, stats: dict[str, Any], ttfta: dict[str, Any]
) -> str:
    """E-3 真值表：无门槛 → not-adjudicated；有门槛但样本不足 → insufficient-samples；否则 pass/fail。"""
    if threshold is None:
        return "not-adjudicated"
    if key == "ttfta":
        if n < MIN_ACCEPTANCE_SAMPLES:  # 会话级：30/100 都要 insufficient-samples，≥100 才判定
            return "insufficient-samples"
        measured = ttfta.get("ms")
        return "pass" if is_int(measured) and measured <= threshold["p50ms"] else "fail"
    if n < MIN_P50_SAMPLES:
        return "insufficient-samples"
    p50 = stats.get("p50ms")
    p95 = stats.get("p95ms")
    passed = is_int(p50) and is_int(p95) and p50 <= threshold["p50ms"] and p95 <= threshold["p95ms"]
    return "pass" if passed else "fail"


def check_metric_stats(stats: Any, key: str, expected: dict[str, Any], report: Report) -> None:
    where = f"summary.metrics.{key}"
    if not isinstance(stats, dict):
        report.error("E-STATS", f"{where} 必须是对象")
        return

    if key == "ttfta":
        required = ["n", "ms", "segmentId"]
        check_keys(stats, required, where, report)
        if stats.get("n") != expected["n"]:
            report.error("E-STATS", f"{where}.n 应为 {expected['n']}，实际 {stats.get('n')!r}")
        if expected["n"] == 0:
            for field in ("ms", "segmentId"):
                if stats.get(field) is not None:
                    report.error("E-STATS", f"{where}.{field} 在 n=0 时必须为 null（E-6）")
        else:
            for field in ("ms", "segmentId"):
                if stats.get(field) != expected[field]:
                    report.error(
                        "E-STATS", f"{where}.{field} 应为 {expected[field]!r}，实际 {stats.get(field)!r}"
                    )
        return

    required = ["n", "p50ms", "p95ms", "minMs", "maxMs"]
    if key in STAT_METRICS:
        required.append("over4s")
    check_keys(stats, required, where, report)

    if stats.get("n") != expected["n"]:
        report.error("E-STATS", f"{where}.n 应为 {expected['n']}，实际 {stats.get('n')!r}")
    if expected["n"] == 0:
        for field in ("p50ms", "p95ms", "minMs", "maxMs"):
            if stats.get(field) is not None:
                report.error(
                    "E-STATS",
                    f"{where}.{field} 在 n=0 时必须为 null（E-6：测量值不写 0），实际 {stats.get(field)!r}",
                )
    else:
        for field in ("p50ms", "p95ms", "minMs", "maxMs"):
            if stats.get(field) != expected.get(field):
                report.error(
                    "E-STATS",
                    f"{where}.{field} 应为重算值 {expected.get(field)}，实际 {stats.get(field)!r}",
                )
    if key in STAT_METRICS:
        if stats.get("over4s") != expected.get("over4s"):
            report.error(
                "E-STATS",
                f"{where}.over4s 应为重算值 {expected.get('over4s')}，实际 {stats.get('over4s')!r}",
            )


def check_coverage(
    coverage: Any,
    recomputed: dict[str, Any],
    submitted: int,
    dropped: int,
    drop_breakdown: dict[str, Any],
    speak: bool,
    report: Report,
) -> dict[str, list[str]]:
    """按 §10.4 的 C-1/C-2/C-3 判定覆盖率；返回三类的指标清单供报告单列。"""
    result: dict[str, list[str]] = {"c1": [], "c2": [], "c3": []}
    if not isinstance(coverage, dict):
        report.error("E-COVERAGE", "summary.sampleCoverage 必须是对象")
        return result

    expected_keys = list(SEGMENT_METRICS)
    for key in expected_keys:
        if key not in coverage:
            report.error("E-COVERAGE", f"sampleCoverage 缺少段级指标 {key}（E-10）")
    for key in coverage:
        if key not in expected_keys:
            code = "E-MIGRATION" if key in LEGACY_COVERAGE_KEYS else "E-COVERAGE"
            report.error(code, f"sampleCoverage 出现契约外键 {key}；E-10 只允许 {expected_keys}")

    for key in expected_keys:
        item = coverage.get(key)
        if not isinstance(item, dict):
            report.error("E-COVERAGE", f"sampleCoverage.{key} 必须是 {{sample, submitted, ratio}}")
            continue
        if set(item.keys()) != {"sample", "submitted", "ratio"}:
            report.error("E-COVERAGE", f"sampleCoverage.{key} 字段必须恰为 sample/submitted/ratio")
        sample = recomputed["metrics"][key]["n"]
        if item.get("sample") != sample:
            report.error("E-COVERAGE", f"sampleCoverage.{key}.sample 应为 {sample}，实际 {item.get('sample')!r}")
        if item.get("submitted") != submitted:
            report.error(
                "E-COVERAGE",
                f"sampleCoverage.{key}.submitted 必须等于 submittedSegments={submitted}（E-4），实际 {item.get('submitted')!r}",
            )
        expected_ratio = (sample / submitted) if submitted else None
        actual_ratio = item.get("ratio")
        if expected_ratio is None:
            if actual_ratio is not None:
                report.error("E-COVERAGE", f"sampleCoverage.{key}.ratio 在 submitted=0 时必须为 null（E-6）")
        elif not is_number(actual_ratio):
            report.error("E-COVERAGE", f"sampleCoverage.{key}.ratio 必须是数字，实际 {actual_ratio!r}")
        elif abs(actual_ratio - expected_ratio) > 1e-9:
            report.error(
                "E-COVERAGE",
                f"sampleCoverage.{key}.ratio 应为 {expected_ratio:.4f}，实际 {actual_ratio!r}",
            )

        # C-2：模式不可产样 → 只标注，不作为告警或失败依据（F702-4 不得因此加严）。
        if not producible_in_mode(key, speak):
            result["c2"].append(f"{key}={item.get('sample')}/{submitted}")
            continue
        if expected_ratio is None or expected_ratio >= COVERAGE_ALERT:
            continue

        if dropped > 0:
            # C-1：存在丢弃段 → 必须并列非空丢弃原因分布。
            result["c1"].append(f"{key}={sample}/{submitted}")
        else:
            # C-3：无丢弃却缺样 → 只能是该写的打点没写，数据完整性缺陷，F702 判 FAIL。
            result["c3"].append(f"{key}={sample}/{submitted}")
            report.error(
                "E-COVERAGE-C3",
                f"C-3 数据完整性缺陷：{key} 在本模式下可产样，ratio={expected_ratio:.3f}<{COVERAGE_ALERT} 且 "
                f"droppedSegments=0；不存在丢弃偏差，只能是打点缺失，F702 判 FAIL（{sample}/{submitted}）",
            )

    if result["c1"] and not drop_breakdown:
        report.error(
            "E-COVERAGE",
            "C-1：存在丢弃段且可产样指标覆盖率 <90%，但 dropBreakdown 为空；必须并列丢弃原因（"
            + ", ".join(result["c1"])
            + "）",
        )
    return result


def check_summary(
    summary: dict[str, Any],
    segments: list[dict[str, Any]],
    recomputed: dict[str, Any],
    report: Report,
    speak: bool,
) -> dict[str, list[str]]:
    check_keys(summary, SUMMARY_ORDER, "summary", report)
    check_field_order(summary, SUMMARY_ORDER, "summary", report)
    if summary.get("type") != "summary":
        report.error("E-SUMMARY", 'summary 行 type 必须为 "summary"')

    for key in summary:
        if key in LEGACY_SUMMARY_KEYS:
            report.error(
                "E-MIGRATION",
                f"summary 出现旧键 {key}；E-10 只允许 metrics 八键结构，不得两套并存",
            )

    counts = {
        "submittedSegments": len(segments),
        "completedSegments": sum(1 for item in segments if item.get("state") == "completed"),
        "droppedSegments": sum(1 for item in segments if item.get("state") == "dropped"),
    }
    for key, expected in counts.items():
        if summary.get(key) != expected:
            report.error("E-COUNTS", f"summary.{key} 应为 {expected}，实际 {summary.get(key)!r}")
    if counts["submittedSegments"] == 0:
        report.error("E-EMPTY-SEGMENTS", "0 段不写文件（契约 §4.2），summary.submittedSegments 不得为 0")

    drop_breakdown = summary.get("dropBreakdown")
    if not isinstance(drop_breakdown, dict):
        report.error("E-DROP-BREAKDOWN", "summary.dropBreakdown 必须是对象")
        drop_breakdown = {}
    observed: dict[str, int] = {}
    for item in segments:
        reason = item.get("dropReason")
        if isinstance(reason, str):
            observed[reason] = observed.get(reason, 0) + 1
    for reason, count in observed.items():
        if drop_breakdown.get(reason) != count:
            report.error(
                "E-DROP-BREAKDOWN",
                f"dropBreakdown 未如实记录 {reason}：应 {count}，实际 {drop_breakdown.get(reason)!r}",
            )
    for reason, count in drop_breakdown.items():
        if not is_int(count) or count < 0:
            report.error("E-DROP-BREAKDOWN", f"dropBreakdown.{reason} 必须是非负整数")

    metrics = summary.get("metrics")
    if not isinstance(metrics, dict):
        report.error("E-METRICS", "summary.metrics 必须是对象（E-10）")
        metrics = {}
    for key in METRIC_KEYS:
        if key not in metrics:
            report.error("E-METRICS", f"summary.metrics 缺少指标 {key}（E-10 固定 8 键）")
    for key in metrics:
        if key not in METRIC_KEYS:
            code = "E-MIGRATION" if key in LEGACY_SUMMARY_KEYS else "E-METRICS"
            report.error(code, f"summary.metrics 出现契约外键 {key}；只允许 {list(METRIC_KEYS)}")

    for key in ("sl", "cf", "tl", "mt", "ttsFirstPacket", "playStart", "asrFinalize"):
        if key in metrics:
            check_metric_stats(metrics[key], key, recomputed["metrics"][key], report)
    if "ttfta" in metrics:
        check_metric_stats(metrics["ttfta"], "ttfta", recomputed["ttfta"], report)

    coverage_info = check_coverage(
        summary.get("sampleCoverage"),
        recomputed,
        counts["submittedSegments"],
        counts["droppedSegments"],
        drop_breakdown,
        speak,
        report,
    )

    sufficiency = summary.get("sufficiency")
    if not isinstance(sufficiency, dict):
        report.error("E-SUFFICIENCY", "summary.sufficiency 必须是对象")
        sufficiency = {}
    for key in METRIC_KEYS:
        if key not in sufficiency:
            report.error("E-SUFFICIENCY", f"summary.sufficiency 缺少指标 {key}（E-10）")
    for key in sufficiency:
        if key not in METRIC_KEYS:
            report.error("E-SUFFICIENCY", f"summary.sufficiency 出现契约外键 {key}")
            continue
        value = sufficiency[key]
        if value not in SUFFICIENCY_STATES:
            report.error(
                "E-SUFFICIENCY",
                f"summary.sufficiency.{key} 出现契约外状态 {value!r}（只允许 acceptance/descriptive/insufficient）",
            )
            continue
        expected = expected_sufficiency(recomputed["counts_by_metric"].get(key, 0))
        if value != expected:
            report.error(
                "E-SUFFICIENCY",
                f"summary.sufficiency.{key} 应为 {expected}（n={recomputed['counts_by_metric'].get(key)}），实际 {value}",
            )

    profile = summary.get("thresholdProfile")
    thresholds: dict[str, Any] = {key: None for key in METRIC_KEYS}
    if not isinstance(profile, dict):
        report.error("E-THRESHOLD", "summary.thresholdProfile 必须是对象")
    else:
        for key in profile:
            if key not in {"id", "metrics"}:
                code = "E-MIGRATION" if key.startswith(("sl", "cf", "ttfta")) else "E-THRESHOLD"
                report.error(code, f"thresholdProfile 出现旧键/契约外键 {key}；E-10 只允许 id + metrics")
        if not isinstance(profile.get("id"), str) or not profile.get("id"):
            report.error("E-THRESHOLD", "thresholdProfile.id 必须是非空字符串")
        elif profile.get("id") != THRESHOLD_PROFILE_ID:
            report.error(
                "E-THRESHOLD",
                f'thresholdProfile.id 应为 "{THRESHOLD_PROFILE_ID}"，实际 {profile.get("id")!r}',
            )
        threshold_metrics = profile.get("metrics")
        if not isinstance(threshold_metrics, dict):
            report.error("E-THRESHOLD", "thresholdProfile.metrics 必须是对象（E-10 固定 8 键）")
            threshold_metrics = {}
        for key in METRIC_KEYS:
            if key not in threshold_metrics:
                report.error("E-THRESHOLD", f"thresholdProfile.metrics 缺少指标 {key}（E-10）")
                continue
            value = threshold_metrics[key]
            if key in THRESHOLDS:
                if not isinstance(value, dict) or set(value.keys()) != {"p50ms", "p95ms"}:
                    report.error(
                        "E-THRESHOLD", f"thresholdProfile.metrics.{key} 必须是 {{p50ms, p95ms}}"
                    )
                elif value["p50ms"] != THRESHOLDS[key]["p50ms"] or value["p95ms"] != THRESHOLDS[key]["p95ms"]:
                    report.error(
                        "E-THRESHOLD",
                        f"thresholdProfile.metrics.{key} 应为 NFR-02 的 {THRESHOLDS[key]}，实际 {value}",
                    )
                else:
                    thresholds[key] = value
            elif value is not None:
                report.error(
                    "E-THRESHOLD",
                    f"thresholdProfile.metrics.{key} 本期无门槛，必须为 null，实际 {value!r}（E-3/D-19）",
                )

    verdict = summary.get("verdict")
    if not isinstance(verdict, dict):
        report.error("E-VERDICT", "summary.verdict 必须是对象")
        verdict = {}
    for key in METRIC_KEYS:
        if key not in verdict:
            report.error("E-VERDICT", f"summary.verdict 缺少指标 {key}（E-10）")
            continue
        value = verdict[key]
        if value not in VERDICT_STATES:
            report.error("E-VERDICT", f"summary.verdict.{key} 出现契约外状态 {value!r}")
            continue
        n = recomputed["counts_by_metric"].get(key, 0)
        stats = recomputed["metrics"].get(key, {})
        expected = expected_verdict(key, n, thresholds[key], stats, recomputed["ttfta"])
        if value != expected:
            report.error(
                "E-VERDICT",
                f"summary.verdict.{key} 应为 {expected}（门槛={'有' if thresholds[key] else '无'}, n={n}），实际 {value}",
            )
    for key in verdict:
        if key not in METRIC_KEYS:
            report.error("E-VERDICT", f"summary.verdict 出现契约外键 {key}")

    return coverage_info


def recompute(segments: list[dict[str, Any]]) -> dict[str, Any]:
    completed = [item for item in segments if item.get("state") == "completed"]

    def derive(field: str) -> list[int]:
        return [item[field] for item in completed if is_int(item.get(field))]

    def derive_sl() -> list[int]:
        return [
            item["firstPlaybackFrameSubmittedAtMs"] - item["pcmEndMs"]
            for item in completed
            if is_int(item.get("firstPlaybackFrameSubmittedAtMs")) and is_int(item.get("pcmEndMs"))
        ]

    def derive_cf() -> list[int]:
        return [
            item["firstPlaybackFrameSubmittedAtMs"] - item["commitTriggeredAtMs"]
            for item in completed
            if is_int(item.get("firstPlaybackFrameSubmittedAtMs"))
            and is_int(item.get("commitTriggeredAtMs"))
        ]

    def derive_tl() -> list[int]:
        return [
            item["translationCompletedAtMs"] - item["pcmEndMs"]
            for item in completed
            if is_int(item.get("translationCompletedAtMs")) and is_int(item.get("pcmEndMs"))
        ]

    stage_sources = {
        "mt": "mtMs",
        "ttsFirstPacket": "ttsFirstPacketMs",
        "playStart": "playStartMs",
        "asrFinalize": "asrFinalizeMs",
    }

    submitted = len(segments)
    metrics = {
        "sl": summarize(derive_sl(), include_over4s=True),
        "cf": summarize(derive_cf(), include_over4s=True),
        "tl": summarize(derive_tl(), include_over4s=True),
    }
    for key, field in stage_sources.items():
        metrics[key] = summarize(derive(field))
    for value in metrics.values():
        value["coverage"] = (value["n"] / submitted) if submitted else None

    first_played = next(
        (item for item in segments if is_int(item.get("firstPlaybackFrameSubmittedAtMs"))), None
    )
    ttfta = {
        "n": 1 if first_played else 0,
        "ms": (
            first_played["firstPlaybackFrameSubmittedAtMs"] - first_played["pcmStartMs"]
            if first_played
            else None
        ),
        "segmentId": first_played.get("segmentId") if first_played else None,
    }

    drop_breakdown: dict[str, int] = {}
    for item in segments:
        if item.get("state") == "dropped" and isinstance(item.get("dropReason"), str):
            reason = item["dropReason"]
            drop_breakdown[reason] = drop_breakdown.get(reason, 0) + 1

    counts_by_metric = {key: metrics[key]["n"] for key in metrics}
    counts_by_metric["ttfta"] = ttfta["n"]

    return {
        "metrics": metrics,
        "ttfta": ttfta,
        "dropBreakdown": drop_breakdown,
        "counts": {
            "submitted": submitted,
            "completed": len(completed),
            "dropped": submitted - len(completed),
        },
        "counts_by_metric": counts_by_metric,
    }


def parse_tsv(path: Path, report: Report) -> dict[str, int | None] | None:
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        report.error("E-TSV", f"无法读取 TSV：{exc}")
        return None

    lines = text.splitlines()
    header_index = next(
        (i for i, line in enumerate(lines) if line.startswith("序号\t") and "首帧延迟(毫秒)" in line),
        None,
    )
    if header_index is None:
        report.error("E-TSV", "TSV 未找到含「首帧延迟(毫秒)」的表头行")
        return None

    rows: dict[str, int | None] = {}
    for line in lines[header_index + 1 :]:
        if not line.strip():
            continue
        cells = line.split("\t")
        if len(cells) != 8:
            report.error("E-TSV", f"TSV 行列数应为 8，实际 {len(cells)}")
            continue
        segment_id, latency = cells[0], cells[7]
        if segment_id in rows:
            report.error("E-TSV", f"TSV 出现重复段标识：{segment_id}")
        if latency == "":
            rows[segment_id] = None
        else:
            try:
                rows[segment_id] = int(round(float(latency)))
            except ValueError:
                report.error("E-TSV", f"TSV 首帧延迟不是数字：{latency!r}")
    return rows


def check_tsv(rows: dict[str, int | None], segments: list[dict[str, Any]], report: Report) -> None:
    expected: dict[str, int | None] = {}
    for item in segments:
        segment_id = item.get("segmentId")
        if not isinstance(segment_id, str):
            continue
        if is_int(item.get("firstPlaybackFrameSubmittedAtMs")) and is_int(item.get("pcmEndMs")):
            expected[segment_id] = item["firstPlaybackFrameSubmittedAtMs"] - item["pcmEndMs"]
        else:
            expected[segment_id] = None

    if set(rows) != set(expected):
        report.error(
            "E-TSV",
            f"TSV 与 JSONL 的段集合不一致：仅 TSV {sorted(set(rows) - set(expected))}，"
            f"仅 JSONL {sorted(set(expected) - set(rows))}",
        )
    for segment_id, value in expected.items():
        if segment_id in rows and rows[segment_id] != value:
            report.error(
                "E-TSV",
                f"段 {segment_id} 的 TSV「首帧延迟」{rows[segment_id]!r} ≠ 重算 slEstMs {value!r}",
            )


def check_file_name(path: Path, session_id: str | None, report: Report) -> None:
    """E-1 R-1/R-2：文件名 = sessionId 去掉末尾 -<pid> 后加 .latency.jsonl，且后缀必须是纯数字。"""
    if session_id is None or not SESSION_ID_RE.match(session_id):
        return
    stem, _, pid = session_id.rpartition("-")
    if not STEM_RE.match(stem) or not pid.isdigit():
        report.error("E-SESSION-ID", f"sessionId 无法拆出 stem 与纯数字 pid：{session_id!r}")
        return
    expected_name = f"{stem}.latency.jsonl"
    if path.name != expected_name:
        report.error(
            "E-FILENAME",
            f"文件名应为 sessionId 去 pid 的 stem + .latency.jsonl（E-1 R-1）：期望 {expected_name}，实际 {path.name}",
        )


def validate(path: Path, tsv_path: Path | None) -> tuple[Report, dict[str, Any]]:
    report = Report()
    result: dict[str, Any] = {"file": str(path), "ok": False, "errors": [], "warnings": []}

    records = load_lines(path, report)
    if records is None:
        result["errors"] = report.errors
        return report, result
    if not records:
        report.error("E-EMPTY", "文件没有任何记录")
        result["errors"] = report.errors
        return report, result

    if records[0].get("type") != "session":
        report.error("E-ORDER-RECORD", "第 1 条记录必须是 type=session")
    if records[-1].get("type") != "summary":
        report.error("E-ORDER-RECORD", "最后一条记录必须是 type=summary")

    sessions = [item for item in records if item.get("type") == "session"]
    summaries = [item for item in records if item.get("type") == "summary"]
    if len(sessions) != 1:
        report.error("E-ORDER-RECORD", f"文件应恰有 1 条 session 记录，实际 {len(sessions)}")
    if len(summaries) > 1:
        report.error("E-ORDER-RECORD", f"文件应至多 1 条 summary 记录，实际 {len(summaries)}")

    known_types = {"session", "segment", "summary"}
    for index, item in enumerate(records, start=1):
        if item.get("type") not in known_types:
            report.error("E-ORDER-RECORD", f"第 {index} 条记录 type 非法：{item.get('type')!r}")

    session_id = check_session(records[0], report) if records[0].get("type") == "session" else None

    segments: list[dict[str, Any]] = []
    for item in records[1:]:
        if item.get("type") != "segment":
            continue
        segments.append(check_segment(item, session_id, len(segments) + 1, report))

    ids = [item.get("segmentId") for item in segments if isinstance(item.get("segmentId"), str)]
    for previous, current in zip(ids, ids[1:]):
        if natural_key(current) <= natural_key(previous):
            report.error(
                "E-ORDER-SEGMENT", f"segmentId 未按单调递增排列：{previous} → {current}"
            )

    computed = recompute(segments)
    result["recomputed"] = computed

    config = records[0].get("config")
    speak = isinstance(config, dict) and config.get("speak") is True
    result["speak"] = speak

    if summaries:
        result["coverage"] = check_summary(summaries[0], segments, computed, report, speak)

    check_file_name(path, session_id, report)

    if tsv_path is not None:
        rows = parse_tsv(tsv_path, report)
        if rows is not None:
            check_tsv(rows, segments, report)

    result["ok"] = report.ok
    result["errors"] = report.errors
    result["warnings"] = report.warnings
    return report, result


def print_human(result: dict[str, Any]) -> None:
    print(f"文件：{result['file']}")
    for item in result.get("errors", []):
        print(f"[ERROR {item['code']}] {item['message']}")
    for item in result.get("warnings", []):
        print(f"[WARN  {item['code']}] {item['message']}")

    computed = result.get("recomputed")
    if computed:
        print("重算（仅用原始打点，E-10 八指标）：")
        for key in METRIC_KEYS:
            if key == "ttfta":
                item = computed["ttfta"]
                print(f"  ttfta: n={item['n']} ms={item['ms']} segment={item['segmentId']}")
                continue
            item = computed["metrics"][key]
            coverage = item.get("coverage")
            coverage_text = "n/a" if coverage is None else f"{coverage:.0%}"
            print(
                f"  {key}: n={item['n']} p50={item['p50ms']} p95={item['p95ms']} "
                f"min={item['minMs']} max={item['maxMs']} coverage={coverage_text}"
            )
        breakdown = computed["dropBreakdown"]
        print(f"丢弃原因分布：{breakdown if breakdown else '{}（无丢弃段）'}")
        coverage_info = result.get("coverage") or {}
        c1 = coverage_info.get("c1") or []
        c2 = coverage_info.get("c2") or []
        c3 = coverage_info.get("c3") or []
        if c2:
            print(
                "[C-2] 该指标本期无样本（模式原因：" + ("不播报" if not result.get("speak", True) else "模式不可产样")
                + "）：" + ", ".join(c2) + "；不算缺陷，不据此判 FAIL"
            )
        if c1:
            print("[C-1] 存在丢弃段且覆盖率 <90%：引用 P50/P95 必须并列上述丢弃原因（D-19/E-4）：" + ", ".join(c1))
        if c3:
            print(
                "[C-3][FAIL] 数据完整性缺陷（无丢弃段却缺打点），F702 判 FAIL，必须单列：" + ", ".join(c3)
            )

    print("结论：" + ("通过" if result.get("ok") else "存在契约违规"))
    print(f"error={len(result.get('errors', []))} warning={len(result.get('warnings', []))}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="校验 FR-702 延迟 JSONL 并独立重算 SL/CF/TL/TTFTA（契约 §4 + §10 E-1～E-11）"
    )
    parser.add_argument("jsonl", type=Path, help="session-*.latency.jsonl")
    parser.add_argument("--tsv", type=Path, default=None, help="同会话 TSV，校验 F702-7 同源")
    parser.add_argument("--json", action="store_true", help="输出机器可读 JSON")
    args = parser.parse_args(argv)

    if not args.jsonl.is_file():
        print(f"[ERROR E-IO] 文件不存在：{args.jsonl}", file=sys.stderr)
        return 2

    report, result = validate(args.jsonl, args.tsv)
    if args.json:
        print(json.dumps(result, ensure_ascii=False, indent=2))
    else:
        print_human(result)
    return 0 if report.ok else 1


if __name__ == "__main__":
    sys.exit(main())
