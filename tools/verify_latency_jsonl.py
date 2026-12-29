#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""FR-702 延迟 JSONL 取证文件的独立校验与重算脚本。

本脚本只依据《迭代一验收取证契约》§4.3 / §4.4 / §4.5（字段、空值语义、派生公式）
与 §2.4 / §2.5（样本量、覆盖率、最近秩分位）实现，不引用 VoiceTranslator 的实现代码，
因此可用于独立复核 Coder 的导出结果：文件里的派生字段被全部忽略，指标一律从原始打点重算。

用法：
    python3 tools/verify_latency_jsonl.py <session-*.latency.jsonl> [--tsv <session-*.tsv>] [--json]

退出码：
    0  校验通过（可能有 warning）
    1  存在契约违规（error）
    2  文件读取/用法错误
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

# §4.5 派生字段 -> (源字段1, 源字段2)；两项都被减数在前。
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

STAGE_FIELDS = ("mt", "ttsFirstPacket", "playStart", "asrFinalize")
METRIC_KEYS = ("sl", "cf", "ttl", "ttfta")
# sampleCoverage 只对这三个指标（契约 §4.3：{sl, cf, ttl}），TTFTA 是会话级单独字段。
COVERAGE_KEYS = ("sl", "cf", "ttl")

# NFR-02 的四个门槛（毫秒）。cf 门槛未裁定（契约 §7.2 O-2），只校验存在时为正整数。
NFR02_THRESHOLDS = {
    "slP50Ms": 1500,
    "slP95Ms": 2500,
    "ttftaP50Ms": 3000,
    "ttftaP95Ms": 5000,
}

SUFFICIENCY_STATES = {"acceptance", "descriptive", "insufficient"}
VERDICT_STATES = {"pass", "fail", "insufficient-samples", "not-adjudicated"}

MIN_P50_SAMPLES = 30
MIN_ACCEPTANCE_SAMPLES = 100
COVERAGE_ALERT = 0.90

SESSION_ID_RE = re.compile(r"^session-\d{8}-\d{6}-\d+$")
FILE_NAME_RE = re.compile(r"^session-(\d{8}-\d{6})\.latency\.jsonl$")
STARTED_AT_RE = re.compile(
    r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$"
)
INPUT_SOURCE_RE = re.compile(r"^(system-loopback|microphone|app:.+)$")
SEGMENT_ID_RE = re.compile(r"^u-\d{6}$")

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
    """§2.5：最近秩，取排序后第 ceil(p*n) 个样本，不插值。"""
    ordered = sorted(values)
    index = max(0, math.ceil(p * len(ordered)) - 1)
    return ordered[index]


def summarize(values: list[int], with_over4s: bool = False) -> dict[str, Any]:
    if not values:
        return {
            "n": 0,
            "p50ms": None,
            "p95ms": None,
            "minMs": None,
            "maxMs": None,
            "over4s": 0 if with_over4s else None,
        }
    result: dict[str, Any] = {
        "n": len(values),
        "p50ms": percentile_nearest_rank(values, 0.5),
        "p95ms": percentile_nearest_rank(values, 0.95),
        "minMs": min(values),
        "maxMs": max(values),
    }
    if with_over4s:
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
        report.warn("W-NO-EOL", "文件末尾没有 LF；追加写入时最后一行可能被截断")

    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        report.error("E-ENCODING", f"不是合法 UTF-8：{exc}")
        return None

    records: list[dict[str, Any]] = []
    for number, line in enumerate(text.split("\n"), start=1):
        if line == "" and number == len(text.split("\n")):
            break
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


def check_field_order(
    record: dict[str, Any], expected: list[str], where: str, report: Report
) -> None:
    indexes = [i for i, key in enumerate(record.keys()) if key in expected]
    index_of = {key: i for i, key in enumerate(expected)}
    last = -1
    for position in indexes:
        key = list(record.keys())[position]
        order = index_of[key]
        if order < last:
            report.error("E-ORDER", f"{where} 字段顺序与契约 §4.3 不一致：{key}")
            return
        last = order


def check_keys(
    record: dict[str, Any],
    required: list[str],
    where: str,
    report: Report,
    allowed_extra: bool = True,
) -> None:
    missing = [key for key in required if key not in record]
    if missing:
        report.error("E-FIELD", f"{where} 缺少字段：{', '.join(missing)}")
    if not allowed_extra:
        extra = [key for key in record if key not in required]
        if extra:
            report.error("E-FIELD", f"{where} 出现契约外字段：{', '.join(extra)}")


def scan_text(text: str, where: str, report: Report) -> None:
    for pattern in SECRET_VALUE_RES:
        if pattern.search(text):
            report.error("E-SECRET", f"{where} 疑似包含密钥值（匹配 {pattern.pattern}）")
    for pattern in USER_PATH_RES:
        if pattern.search(text):
            report.error("E-PATH", f"{where} 包含用户绝对路径（匹配 {pattern.pattern}）")


def walk_keys(value: Any, where: str, report: Report) -> None:
    if isinstance(value, dict):
        for key, child in value.items():
            if SECRET_KEY_RE.search(str(key)):
                report.error("E-SECRET", f"{where} 出现疑似密钥字段名：{key}")
            walk_keys(child, f"{where}.{key}", report)
    elif isinstance(value, list):
        for index, child in enumerate(value):
            walk_keys(child, f"{where}[{index}]", report)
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
        report.error("E-SESSION-ID", f"sessionId 不符合 session-<yyyyMMdd-HHmmss>-<pid>：{session_id!r}")

    started_at = record.get("startedAt")
    if not isinstance(started_at, str) or not STARTED_AT_RE.match(started_at):
        report.error("E-STARTED-AT", f"startedAt 必须为带偏移的 ISO 8601：{started_at!r}")

    if record.get("clock") != "session-monotonic":
        report.error("E-CLOCK", f'clock 必须为 "session-monotonic"，实际 {record.get("clock")!r}')
    if record.get("clockOrigin") != "capture-start":
        report.error(
            "E-CLOCK", f'clockOrigin 必须为 "capture-start"，实际 {record.get("clockOrigin")!r}'
        )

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
        if "ducking" not in config:
            report.error("E-CONFIG", "config.ducking 缺失")
        model = config.get("model")
        if not isinstance(model, dict):
            report.error("E-CONFIG", "config.model 必须是对象")
        else:
            for key in ("asr", "mt", "tts"):
                if not isinstance(model.get(key), str) or not model.get(key):
                    report.error("E-CONFIG", f"config.model.{key} 必须是非空字符串")

    walk_keys(record, "session", report)
    return session_id if isinstance(session_id, str) else None


def check_segment(
    record: dict[str, Any], session_id: str | None, index: int, report: Report
) -> dict[str, Any] | None:
    where = f"segment[{index}]"
    check_keys(record, SEGMENT_FIELDS, where, report)
    check_field_order(record, SEGMENT_FIELDS, where, report)

    if record.get("type") != "segment":
        report.error("E-SEGMENT", f'{where} type 必须为 "segment"')
    if session_id is not None and record.get("sessionId") != session_id:
        report.error("E-SESSION-ID", f"{where} sessionId 与 session 行不一致")

    segment_id = record.get("segmentId")
    if not isinstance(segment_id, str) or not something_id(segment_id):
        report.error("E-SEGMENT-ID", f"{where} segmentId 非法：{segment_id!r}")

    state = record.get("state")
    if state not in {"completed", "dropped"}:
        report.error("E-STATE", f'{where} state 必须是 "completed" 或 "dropped"，实际 {state!r}')

    drop_reason = record.get("dropReason")
    if state == "dropped":
        if not isinstance(drop_reason, str):
            report.error("E-DROPREASON", f"{where} 丢弃段 dropReason 必须非空")
        elif drop_reason not in DROP_REASONS:
            report.error("E-DROPREASON", f"{where} dropReason 不在 SegmentDropReason 取值域：{drop_reason}")
    elif drop_reason is not None:
        report.error("E-DROPREASON", f"{where} 非丢弃段 dropReason 必须为 null")

    drop_detail = record.get("dropDetail")
    if drop_detail is not None and not isinstance(drop_detail, str):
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

    basis = record.get("pcmEndBasis")
    if basis not in PCM_END_BASIS:
        report.error(
            "E-BASIS",
            f"{where} pcmEndBasis 不在契约取值域 {sorted(PCM_END_BASIS)}：{basis!r}",
        )
    if basis == "forced-truncation" and record.get("forcedTruncation") is not True:
        report.warn("W-BASIS", f"{where} pcmEndBasis=forced-truncation 但 forcedTruncation=false")

    duration = record.get("durationMs")
    if not is_int(duration):
        report.error("E-DURATION", f"{where} durationMs 必须是非负整数")
    elif is_int(pcm_start) and is_int(pcm_end) and duration != pcm_end - pcm_start:
        report.error(
            "E-DURATION",
            f"{where} durationMs 应等于 pcmEndMs-pcmStartMs={pcm_end - pcm_start}，实际 {duration}",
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
                f"{where} {key}=0；契约 §4.4.2 规定缺失打点必须 null（0 只允许用于首单元 pcmStartMs）",
            )

    text_fields = ("sourceText", "translatedText")
    for key in text_fields:
        value = record.get(key)
        if value is not None and not isinstance(value, str):
            report.error("E-TEXT", f"{where} {key} 必须是字符串或 null")

    echo = record.get("echoStrategy")
    if echo is not None and echo not in ECHO_STRATEGIES:
        report.error("E-ECHO", f"{where} echoStrategy 取值非法：{echo!r}")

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
    walk_keys(record, where, report)
    return record


def something_id(value: str) -> bool:
    return bool(value) and bool(re.match(r"^[A-Za-z][A-Za-z0-9_-]*\d+$", value))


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

    commit = record.get("commitTriggeredAtMs")
    pcm_end = record.get("pcmEndMs")
    if is_int(commit) and is_int(pcm_end) and commit < pcm_end:
        report.warn(
            "W-COMMIT",
            f"{where} commitTriggeredAtMs={commit} 早于 pcmEndMs={pcm_end}，"
            "与 §2.1「CF ≤ SL_est - maxSentenceSilence」的解析关系不符",
        )


def check_derived(record: dict[str, Any], where: str, report: Report) -> None:
    for derived, (left, right) in DERIVED.items():
        if derived not in record:
            continue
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
                    f"{where} {derived} 应为 {left}-{right}={expected}，实际 {actual}（疑似写死或计算错误）",
                )
        else:
            if record.get(derived) is not None:
                report.error(
                    "E-DERIVED",
                    f"{where} {derived} 在原始打点缺失时必须为 null，实际 {record.get(derived)!r}",
                )

    sl = record.get("slEstMs")
    over = record.get("over4s")
    if not isinstance(over, bool):
        if is_int(over):
            report.warn("W-OVER4S", f"{where} over4s 是契约要求的 bool，实际整数值 {over}")
        else:
            report.error("E-OVER4S", f"{where} over4s 必须是 bool")
    elif is_int(sl) and over != (sl > 4000):
        report.error(
            "E-OVER4S", f"{where} over4s 应为 slEstMs>4000={sl > 4000}，实际 {over}"
        )


def natural_key(segment_id: str) -> tuple[int, str]:
    match = re.search(r"(\d+)$", segment_id or "")
    if match:
        return (int(match.group(1)), segment_id)
    return (-1, segment_id or "")


def parse_summary(record: dict[str, Any], report: Report) -> None:
    required = [
        "type",
        "submittedSegments",
        "completedSegments",
        "droppedSegments",
        "dropBreakdown",
        "sampleCoverage",
        "slEst",
        "commitToFirstFrame",
        "tlEst",
        "stages",
        "ttfta",
        "sufficiency",
        "thresholdProfile",
        "verdict",
    ]
    check_keys(record, required, "summary", report)
    check_field_order(record, required, "summary", report)
    if record.get("type") != "summary":
        report.error("E-SUMMARY", 'summary 行 type 必须为 "summary"')


def check_stats_object(
    stats: Any,
    where: str,
    expected: dict[str, Any],
    report: Report,
    require_bounds: bool = True,
) -> None:
    if not isinstance(stats, dict):
        report.error("E-STATS", f"{where} 必须是对象")
        return
    keys = ["n", "p50ms", "p95ms"]
    if require_bounds:
        keys += ["minMs", "maxMs"]
    if "over4s" in stats or where.endswith("slEst"):
        keys.append("over4s")
    check_field_order(stats, keys, where, report)
    if where.endswith("slEst") and "over4s" not in stats:
        report.error("E-STATS", f"{where}.over4s 缺失（NFR-02 单段 >4s 计数）")

    if stats.get("n") != expected["n"]:
        report.error("E-STATS", f"{where}.n 应为重算值 {expected['n']}，实际 {stats.get('n')!r}")
    if expected["n"] == 0:
        for key in ("p50ms", "p95ms", "minMs", "maxMs"):
            if key in stats and stats[key] is not None:
                report.warn(
                    "W-STATS-NULL",
                    f"{where}.{key} 在 n=0 时应为 null，实际 {stats[key]!r}",
                )
        return
    for key in ("p50ms", "p95ms", "minMs", "maxMs"):
        if key in stats and stats.get(key) != expected.get(key):
            report.error(
                "E-STATS",
                f"{where}.{key} 应为重算值 {expected.get(key)}，实际 {stats.get(key)!r}",
            )
    if "over4s" in stats and stats.get("over4s") != expected.get("over4s"):
        report.error(
            "E-STATS",
            f"{where}.over4s 应为重算值 {expected.get('over4s')}，实际 {stats.get('over4s')!r}",
        )


def check_summary(
    summary: dict[str, Any],
    segments: list[dict[str, Any]],
    recomputed: dict[str, Any],
    report: Report,
    speak: bool,
) -> None:
    parse_summary(summary, report)

    counts = {
        "submittedSegments": len(segments),
        "completedSegments": sum(1 for item in segments if item.get("state") == "completed"),
        "droppedSegments": sum(1 for item in segments if item.get("state") == "dropped"),
    }
    for key, expected in counts.items():
        if summary.get(key) != expected:
            report.error("E-COUNTS", f"summary.{key} 应为 {expected}，实际 {summary.get(key)!r}")

    drop_breakdown = summary.get("dropBreakdown")
    if not isinstance(drop_breakdown, dict):
        report.error("E-DROP-BREAKDOWN", "summary.dropBreakdown 必须是对象")
        drop_breakdown = {}
    else:
        observed: dict[str, int] = {}
        for item in segments:
            reason = item.get("dropReason")
            if isinstance(reason, str):
                observed[reason] = observed.get(reason, 0) + 1
        for reason, count in observed.items():
            if drop_breakdown.get(reason) != count:
                report.error(
                    "E-DROP-BREAKDOWN",
                    f"summary.dropBreakdown 未如实记录丢弃原因 {reason}：应 {count}，实际 {drop_breakdown.get(reason)!r}",
                )
        for reason, count in drop_breakdown.items():
            if not is_int(count) or count < 0:
                report.error("E-DROP-BREAKDOWN", f"dropBreakdown.{reason} 必须是非负整数")

    coverage = summary.get("sampleCoverage")
    if not isinstance(coverage, dict):
        report.error("E-COVERAGE", "summary.sampleCoverage 必须是对象")
        coverage = {}
    submitted = counts["submittedSegments"]
    low_coverage: list[str] = []
    for key in COVERAGE_KEYS:
        item = coverage.get(key)
        if not isinstance(item, dict):
            report.error("E-COVERAGE", f"sampleCoverage.{key} 必须是 {{sample, submitted}}")
            continue
        sample = item.get("sample")
        claimed_submitted = item.get("submitted")
        metric_key = {"sl": "sl", "cf": "cf", "ttl": "tl"}[key]
        expected_sample = recomputed["metrics"][metric_key]["n"]
        if sample != expected_sample:
            report.error(
                "E-COVERAGE",
                f"sampleCoverage.{key}.sample 应为重算入样数 {expected_sample}，实际 {sample!r}",
            )
        if claimed_submitted != submitted:
            report.warn(
                "W-COVERAGE-SUBMITTED",
                f"sampleCoverage.{key}.submitted={claimed_submitted!r} 与提交段数 {submitted} 不一致（契约 §2.4 用「提交段」作分母）",
            )
        if submitted > 0 and is_int(sample):
            ratio = sample / submitted
            # 不播报模式（D-18）按契约 §2.4 本来就不产生 SL/CF 样本，
            # 这不是「丢弃难段」，不适用「覆盖率 <90% 必须并列丢弃原因」。
            if ratio < COVERAGE_ALERT and (speak or key == "ttl"):
                low_coverage.append(f"{key}={sample}/{submitted}")
    if low_coverage and not drop_breakdown:
        report.error(
            "E-COVERAGE",
            "入样覆盖率 <90% 但 dropBreakdown 为空；按用户批准规则必须并列丢弃原因分布（"
            + ", ".join(low_coverage)
            + "）",
        )

    check_stats_object(
        summary.get("slEst"), "summary.slEst", recomputed["metrics"]["sl"], report
    )
    check_stats_object(
        summary.get("commitToFirstFrame"),
        "summary.commitToFirstFrame",
        recomputed["metrics"]["cf"],
        report,
    )
    check_stats_object(summary.get("tlEst"), "summary.tlEst", recomputed["metrics"]["tl"], report)

    stages = summary.get("stages")
    if not isinstance(stages, dict):
        report.error("E-STAGES", "summary.stages 必须是对象")
    else:
        for key in STAGE_FIELDS:
            if key not in stages:
                report.error("E-STAGES", f"summary.stages 缺少 {key}")
                continue
            check_stats_object(
                stages[key],
                f"summary.stages.{key}",
                recomputed["stages"][key],
                report,
                require_bounds=False,
            )

    ttfta = summary.get("ttfta")
    if not isinstance(ttfta, dict):
        report.error("E-TTFTA", "summary.ttfta 必须是对象")
    else:
        expected_ttfta = recomputed["ttfta"]
        if ttfta.get("n") != expected_ttfta["n"]:
            report.error(
                "E-TTFTA",
                f"summary.ttfta.n 应为重算值 {expected_ttfta['n']}，实际 {ttfta.get('n')!r}",
            )
        if expected_ttfta["n"] == 1:
            if ttfta.get("ms") != expected_ttfta["ms"]:
                report.error(
                    "E-TTFTA",
                    f"summary.ttfta.ms 应为重算值 {expected_ttfta['ms']}，实际 {ttfta.get('ms')!r}",
                )
            if ttfta.get("segmentId") != expected_ttfta["segmentId"]:
                report.error(
                    "E-TTFTA",
                    f"summary.ttfta.segmentId 应为首个出声段 {expected_ttfta['segmentId']}，实际 {ttfta.get('segmentId')!r}",
                )
        elif is_int(expected_ttfta["n"]) and expected_ttfta["n"] == 0:
            for key in ("ms", "segmentId"):
                if ttfta.get(key) is not None:
                    report.warn("W-TTFTA-NULL", f"summary.ttfta.{key} 在 n=0 时应为 null")
        if ttfta.get("n") not in (0, 1):
            report.error("E-TTFTA", f"summary.ttfta.n 只能是 0 或 1，实际 {ttfta.get('n')!r}")

    sufficiency = summary.get("sufficiency")
    if not isinstance(sufficiency, dict):
        report.error("E-SUFFICIENCY", "summary.sufficiency 必须是对象")
    else:
        for key in ("sl", "cf", "ttl", "ttfta"):
            if key not in sufficiency:
                report.error("E-SUFFICIENCY", f"summary.sufficiency 缺少 {key}")
        for key, value in sufficiency.items():
            if value not in SUFFICIENCY_STATES:
                report.error(
                    "E-SUFFICIENCY",
                    f"summary.sufficiency.{key} 出现契约外状态 {value!r}（只允许 acceptance/descriptive/insufficient）",
                )
                continue
            expected = expected_sufficiency(recomputed["sufficiency_basis"].get(key, 0))
            if value != expected:
                report.error(
                    "E-SUFFICIENCY",
                    f"summary.sufficiency.{key} 应为 {expected}（n={recomputed['sufficiency_basis'].get(key)}），实际 {value}",
                )

    profile = summary.get("thresholdProfile")
    thresholds: dict[str, int] = {}
    if not isinstance(profile, dict):
        report.error("E-THRESHOLD", "summary.thresholdProfile 必须是对象")
    else:
        if not isinstance(profile.get("id"), str) or not profile.get("id"):
            report.error("E-THRESHOLD", "thresholdProfile.id 必须是非空字符串")
        for key, expected in NFR02_THRESHOLDS.items():
            if key not in profile:
                report.error("E-THRESHOLD", f"thresholdProfile 缺少 {key}（NFR-02）")
                continue
            if profile.get(key) != expected:
                report.error(
                    "E-THRESHOLD",
                    f"thresholdProfile.{key} 应为 NFR-02 的 {expected}ms，实际 {profile.get(key)!r}",
                )
            else:
                thresholds[key] = expected
        for key in ("cfP50Ms", "cfP95Ms"):
            if key in profile and (not is_int(profile.get(key)) or profile[key] <= 0):
                report.error("E-THRESHOLD", f"thresholdProfile.{key} 存在时必须是正整数")

    verdict = summary.get("verdict")
    if not isinstance(verdict, dict):
        report.error("E-VERDICT", "summary.verdict 必须是对象")
    else:
        for key in METRIC_KEYS:
            if key not in verdict:
                report.error("E-VERDICT", f"summary.verdict 缺少 {key}")
                continue
            value = verdict.get(key)
            if value not in VERDICT_STATES:
                report.error("E-VERDICT", f"summary.verdict.{key} 出现契约外状态 {value!r}")
                continue
            has_threshold = (
                key in {"sl", "ttfta"}
                or (key == "cf" and "cfP50Ms" in profile if isinstance(profile, dict) else False)
            )
            if not has_threshold:
                if value not in {"not-adjudicated", "insufficient-samples"}:
                    report.error(
                        "E-VERDICT",
                        f"summary.verdict.{key} 无门槛时只能是 not-adjudicated/insufficient-samples，实际 {value}",
                    )
                continue
            if recomputed["sufficiency_basis"].get(key, 0) < MIN_P50_SAMPLES and value not in {
                "insufficient-samples",
                "not-adjudicated",
            }:
                report.error(
                    "E-VERDICT",
                    f"summary.verdict.{key} 在 n<{MIN_P50_SAMPLES} 时不得判定为 {value}",
                )
            if key == "sl" and value == "pass":
                stats = recomputed["metrics"]["sl"]
                if stats["p50ms"] is not None and (
                    stats["p50ms"] > thresholds.get("slP50Ms", 1500)
                    or stats["p95ms"] > thresholds.get("slP95Ms", 2500)
                ):
                    report.error("E-VERDICT", "summary.verdict.sl=pass 与重算分位超过 NFR-02 门槛矛盾")
            if key == "ttfta" and value == "pass":
                ttfta_ms = recomputed["ttfta"]["ms"]
                if ttfta_ms is not None and ttfta_ms > thresholds.get("ttftaP50Ms", 3000):
                    report.error("E-VERDICT", "summary.verdict.ttfta=pass 与重算值超过 NFR-02 门槛矛盾")


def recompute(segments: list[dict[str, Any]]) -> dict[str, Any]:
    completed = [item for item in segments if item.get("state") == "completed"]
    sl_values = [
        item["firstPlaybackFrameSubmittedAtMs"] - item["pcmEndMs"]
        for item in completed
        if is_int(item.get("firstPlaybackFrameSubmittedAtMs")) and is_int(item.get("pcmEndMs"))
    ]
    cf_values = [
        item["firstPlaybackFrameSubmittedAtMs"] - item["commitTriggeredAtMs"]
        for item in completed
        if is_int(item.get("firstPlaybackFrameSubmittedAtMs")) and is_int(item.get("commitTriggeredAtMs"))
    ]
    tl_values = [
        item["translationCompletedAtMs"] - item["pcmEndMs"]
        for item in completed
        if is_int(item.get("translationCompletedAtMs")) and is_int(item.get("pcmEndMs"))
    ]
    stage_values = {
        "mt": [
            item["translationCompletedAtMs"] - item["translationStartedAtMs"]
            for item in completed
            if is_int(item.get("translationCompletedAtMs")) and is_int(item.get("translationStartedAtMs"))
        ],
        "ttsFirstPacket": [
            item["synthesisFirstFrameAtMs"] - item["translationCompletedAtMs"]
            for item in completed
            if is_int(item.get("synthesisFirstFrameAtMs")) and is_int(item.get("translationCompletedAtMs"))
        ],
        "playStart": [
            item["firstPlaybackFrameSubmittedAtMs"] - item["synthesisFirstFrameAtMs"]
            for item in completed
            if is_int(item.get("firstPlaybackFrameSubmittedAtMs")) and is_int(item.get("synthesisFirstFrameAtMs"))
        ],
        "asrFinalize": [
            item["recognitionCompletedAtMs"] - item["pcmEndMs"]
            for item in completed
            if is_int(item.get("recognitionCompletedAtMs")) and is_int(item.get("pcmEndMs"))
        ],
    }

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

    submitted = len(segments)
    metrics = {
        "sl": summarize(sl_values, with_over4s=True),
        "cf": summarize(cf_values, with_over4s=True),
        "tl": summarize(tl_values, with_over4s=True),
    }
    stages = {key: summarize(value) for key, value in stage_values.items()}
    for stats in metrics.values():
        stats["coverage"] = (stats["n"] / submitted) if submitted else 0.0
    stages["mt"]["coverage"] = (stages["mt"]["n"] / submitted) if submitted else 0.0

    drop_breakdown: dict[str, int] = {}
    for item in segments:
        if item.get("state") == "dropped" and isinstance(item.get("dropReason"), str):
            reason = item["dropReason"]
            drop_breakdown[reason] = drop_breakdown.get(reason, 0) + 1

    return {
        "metrics": metrics,
        "stages": stages,
        "ttfta": ttfta,
        "dropBreakdown": drop_breakdown,
        "sufficiency_basis": {
            "sl": metrics["sl"]["n"],
            "cf": metrics["cf"]["n"],
            "ttl": metrics["tl"]["n"],
            "ttfta": ttfta["n"],
            "mt": stages["mt"]["n"],
            "ttsFirstPacket": stages["ttsFirstPacket"]["n"],
            "playStart": stages["playStart"]["n"],
            "asrFinalize": stages["asrFinalize"]["n"],
        },
    }


def parse_tsv(path: Path, report: Report) -> dict[str, int | None] | None:
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        report.error("E-TSV", f"无法读取 TSV：{exc}")
        return None

    header_index = None
    lines = text.splitlines()
    for index, line in enumerate(lines):
        if line.startswith("序号\t") and "首帧延迟(毫秒)" in line:
            header_index = index
            break
    if header_index is None:
        report.error("E-TSV", "TSV 未找到含「首帧延迟(毫秒)」的表头行")
        return None

    rows: dict[str, int | None] = {}
    for line in lines[header_index + 1 :]:
        if not line.strip():
            continue
        cells = line.split("\t")
        if len(cells) != 8:
            report.error("E-TSV", f"TSV 行列数应为 8，实际 {len(cells)}：{line!r}")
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


def check_tsv(
    rows: dict[str, int | None],
    segments: list[dict[str, Any]],
    report: Report,
) -> None:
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
        only_tsv = sorted(set(rows) - set(expected))
        only_jsonl = sorted(set(expected) - set(rows))
        report.error(
            "E-TSV",
            f"TSV 与 JSONL 的段集合不一致：仅 TSV {only_tsv}，仅 JSONL {only_jsonl}",
        )
    for segment_id, value in expected.items():
        if segment_id in rows and rows[segment_id] != value:
            report.error(
                "E-TSV",
                f"段 {segment_id} 的 TSV「首帧延迟」{rows[segment_id]!r} 不等于按 JSONL 原始打点重算的 slEstMs {value!r}",
            )


def validate(path: Path, tsv_path: Path | None) -> tuple[Report, dict[str, Any]]:
    report = Report()
    result: dict[str, Any] = {"file": str(path), "ok": False, "errors": [], "warnings": []}

    records = load_lines(path, report)
    if records is None:
        result["errors"] = report.errors
        result["warnings"] = report.warnings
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

    session_id = check_session(records[0], report) if str(records[0].get("type")) == "session" else None

    segments: list[dict[str, Any]] = []
    for item in records[1:]:
        if item.get("type") != "segment":
            continue
        checked = check_segment(item, session_id, len(segments) + 1, report)
        if checked is not None:
            segments.append(checked)

    ids = [item.get("segmentId") for item in segments if isinstance(item.get("segmentId"), str)]
    for previous, current in zip(ids, ids[1:]):
        if natural_key(current) <= natural_key(previous):
            report.error(
                "E-ORDER-SEGMENT",
                f"segmentId 未按单调递增排列：{previous} → {current}（契约 §4.4.4）",
            )

    computed = recompute(segments)
    result["recomputed"] = computed
    speak = bool(
        isinstance(records[0].get("config"), dict) and records[0]["config"].get("speak") is True
    )
    result["speak"] = speak

    if summaries:
        check_summary(summaries[0], segments, computed, report, speak)

    match = FILE_NAME_RE.match(path.name)
    if not match:
        report.error(
            "E-FILENAME",
            f"文件名应为 session-<yyyyMMdd-HHmmss>.latency.jsonl，实际 {path.name!r}",
        )
    elif session_id is not None and not session_id.startswith(f"session-{match.group(1)}-"):
        report.error("E-FILENAME", f"文件名时间戳与 sessionId 不一致：{path.name} / {session_id}")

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
        metrics = computed["metrics"]
        print(
            "重算（仅用原始打点）："
            f"SL n={metrics['sl']['n']} p50={metrics['sl']['p50ms']} p95={metrics['sl']['p95ms']} "
            f"coverage={metrics['sl']['coverage']:.0%}；"
            f"CF n={metrics['cf']['n']} p50={metrics['cf']['p50ms']} p95={metrics['cf']['p95ms']}；"
            f"TL n={metrics['tl']['n']} p50={metrics['tl']['p50ms']} p95={metrics['tl']['p95ms']}；"
            f"TTFTA n={computed['ttfta']['n']} ms={computed['ttfta']['ms']} "
            f"segment={computed['ttfta']['segmentId']}"
        )
        breakdown = computed["dropBreakdown"]
        print(f"丢弃原因分布：{breakdown if breakdown else '{}（无丢弃段）'}")
        if computed["metrics"]["sl"]["coverage"] < COVERAGE_ALERT:
            if result.get("speak", True):
                print(
                    f"[注意] SL 入样覆盖率 {computed['metrics']['sl']['coverage']:.0%} <90%，"
                    "按用户批准规则必须并列上述丢弃原因，不得单独引用 P50/P95"
                )
            else:
                print(
                    "[注意] 不播报会话（config.speak=false）按契约 §2.4 不产生 SL/CF 样本，"
                    "这不是丢弃；此类会话只能用 TL_est 与 TTFTA=0 描述"
                )

    print("结论：" + ("通过" if result.get("ok") else "存在契约违规"))
    print(f"error={len(result.get('errors', []))} warning={len(result.get('warnings', []))}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="校验 FR-702 延迟 JSONL 并独立重算 SL/CF/TTFTA（契约 §4）"
    )
    parser.add_argument("jsonl", type=Path, help="session-*.latency.jsonl")
    parser.add_argument("--tsv", type=Path, default=None, help="同会话 TSV，校验 F702-7 同源")
    parser.add_argument(
        "--json", action="store_true", help="输出机器可读 JSON（测试与流水线使用）"
    )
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
