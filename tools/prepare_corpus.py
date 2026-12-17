#!/usr/bin/env python3
"""语料预处理：统一转码、3~10 秒筛选、去重、固定 seed 分层抽样、输出冻结清单。

约定与 docs/语料数据管理.md 一致：
  - 输入：voiceData/ 下已解压的 aishell / fleurs_cn / fleurs_en / librispeech
  - 产物：artifacts/eval/wav16k/<corpus>/<uttid>.wav（16 kHz / 单声道 / PCM 16 bit）
          artifacts/eval/manifest-<date>.tsv（冻结清单）
          artifacts/eval/summary-<date>.tsv（各语料漏斗计数）
  - voiceData/ 只读，脚本不写入、不删除、不改名。

用法：
  python tools/prepare_corpus.py
  python tools/prepare_corpus.py --jobs 8 --per-lang 50
  python tools/prepare_corpus.py --corpora aishell,fleurs_cn --limit 20   # 试跑

依赖：ffmpeg（含 ffprobe 非必需）。可用 FFMPEG_BIN 指定绝对路径，或放在
artifacts/tools/ffmpeg/bin/ 下，脚本会自动发现。
"""

from __future__ import annotations

import argparse
import array
import csv
import hashlib
import math
import os
import random
import re
import shutil
import subprocess
import sys
import time
import wave
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from pathlib import Path

SEED_DEFAULT = 20261217
DATE_DEFAULT = "2026-12-17"
SILENCE_DB = "-40dB"
HEAD_KEEP = 0.10            # 首部保留
TAIL_KEEP = 0.15            # 尾部保留
INTERNAL_SILENCE_MAX = 1.0  # 段内静音超过 1.0s 视为多句拼接，丢弃
DUR_MIN, DUR_MAX = 3.0, 10.0
DUR_TOL = 0.05

# 抽样配额（按语种合计 = per-lang，默认 50 + 50 = 100 段）
QUOTAS = {
    "zh": [("aishell", 30), ("fleurs_cn", 20)],
    "en": [("librispeech", 40), ("fleurs_en", 10)],
}
LANG_OF = {"aishell": "zh", "fleurs_cn": "zh", "fleurs_en": "en", "librispeech": "en"}


@dataclass
class Item:
    corpus: str
    lang: str
    sentence_id: str
    src: Path
    rel_src: str
    transcript: str


@dataclass
class Result:
    item: Item
    status: str                 # ok / reject_duration / reject_silence / error
    duration: float = 0.0
    num_samples: int = 0
    wav: Path | None = None
    sha256: str = ""
    detail: str = ""


@dataclass
class CorpusStat:
    discovered: int = 0
    transcoded: int = 0
    reject_duration: int = 0
    reject_silence: int = 0
    errors: int = 0
    dedup: int = 0
    sampled: int = 0
    sampled_hours: float = 0.0
    error_samples: list[str] = field(default_factory=list)


def die(msg: str, code: int = 2) -> None:
    print(f"[FAIL] {msg}", file=sys.stderr)
    raise SystemExit(code)


def find_ffmpeg(explicit: str | None) -> str:
    """按 FFMPEG_BIN → PATH → 仓库内静态构建 → WinGet 目录的顺序定位 ffmpeg。"""
    if explicit:
        p = Path(explicit)
        if p.is_file():
            return str(p)
        die(f"FFMPEG_BIN 指向的文件不存在：{explicit}")

    env = os.environ.get("FFMPEG_BIN")
    if env and Path(env).is_file():
        return env

    found = shutil.which("ffmpeg")
    if found:
        return found

    repo = Path(__file__).resolve().parents[1]
    candidates: list[Path] = []
    candidates += sorted((repo / "artifacts" / "tools").glob("ffmpeg*/bin/ffmpeg.exe"))
    candidates += sorted((repo / "artifacts" / "tools").glob("ffmpeg*/ffmpeg.exe"))
    local = os.environ.get("LOCALAPPDATA")
    if local:
        candidates += sorted(Path(local).glob("Microsoft/WinGet/Packages/Gyan.FFmpeg*/**/bin/ffmpeg.exe"))
        links = Path(local) / "Microsoft" / "WinGet" / "Links" / "ffmpeg.exe"
        if links.is_file():
            candidates.append(links)
    for c in candidates:
        if c.is_file():
            return str(c)

    die(
        "未找到 ffmpeg。安装方式任选其一，然后重试：\n"
        "  1) winget install -e --id Gyan.FFmpeg（安装后重开终端，PATH 需包含 %LOCALAPPDATA%\\Microsoft\\WinGet\\Links）\n"
        "  2) 下载官方静态构建，解压到 artifacts/tools/ffmpeg/（脚本会自动发现）\n"
        "  3) 设置环境变量 FFMPEG_BIN=<ffmpeg.exe 绝对路径>"
    )


def inventory(voice: Path, corpora: set[str]) -> list[Item]:
    items: list[Item] = []

    if "fleurs_cn" in corpora or "fleurs_en" in corpora:
        for corpus in ("fleurs_cn", "fleurs_en"):
            if corpus not in corpora:
                continue
            tsv = voice / f"{corpus}.tsv"
            if not tsv.is_file():
                die(f"缺少 {tsv}")
            with tsv.open(encoding="utf-8", newline="") as f:
                for row in csv.reader(f, delimiter="\t"):
                    # 7 列为正常行；英文表有 2 行因文本含 Tab 变成 6 列，直接跳过
                    if len(row) != 7 or not row[5].isdigit():
                        continue
                    wav = voice / corpus / "test" / row[1]
                    if not wav.is_file():
                        continue
                    items.append(Item(corpus, "zh" if corpus == "fleurs_cn" else "en",
                                      row[0], wav, f"{corpus}/test/{row[1]}", row[3]))

    if "librispeech" in corpora:
        lib = voice / "librispeech test-clean" / "LibriSpeech" / "test-clean"
        if not lib.is_dir():
            die(f"缺少 {lib}")
        for trans in sorted(lib.rglob("*.trans.txt")):
            with trans.open(encoding="utf-8") as f:
                for line in f:
                    line = line.strip()
                    if not line:
                        continue
                    uttid, _, text = line.partition(" ")
                    flac = trans.parent / f"{uttid}.flac"
                    if not flac.is_file():
                        continue
                    rel = flac.relative_to(voice).as_posix()
                    items.append(Item("librispeech", "en", uttid, flac, rel, text.lower()))

    if "aishell" in corpora:
        meta = voice / "speech_asr_aishell_testsets.csv"
        if not meta.is_file():
            die(f"缺少 {meta}")
        # CSV 里的路径形如 speech_asr_aishell_testsets/wav/test/...，以 voiceData 为基准
        missing = 0
        with meta.open(encoding="utf-8", newline="") as f:
            for row in csv.DictReader(f):
                rel = row["Audio:FILE"]
                wav = next((p for p in (voice / rel,
                                        voice / "speech_asr_aishell_testsets" / rel) if p.is_file()), None)
                if wav is None:
                    missing += 1
                    continue
                uttid = wav.stem
                text = re.sub(r"\s+", "", row["Text:LABEL"])
                source_rel = wav.relative_to(voice).as_posix()
                items.append(Item("aishell", "zh", uttid, wav, source_rel, text))
        if missing:
            print(f"[WARN] AISHELL 有 {missing} 条在磁盘上找不到，已跳过", file=sys.stderr)

    # 排序保证去重与抽样在不同文件系统下完全一致
    items.sort(key=lambda it: (it.corpus, it.sentence_id, it.rel_src))
    return items


def safe_unlink(path: Path) -> None:
    """Windows 上偶发文件被扫描/句柄占用，重试几次后放弃（残留文件不影响评测）。"""
    for _ in range(5):
        try:
            path.unlink(missing_ok=True)
            return
        except PermissionError:
            time.sleep(0.1)


def transcode(ffmpeg: str, item: Item, dst: Path) -> Result:
    """ffmpeg 只负责解码/重采样成 16k 单声道 PCM16，静音裁剪与判定在 Python 里做。"""
    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.with_suffix(".tmp.wav")
    cmd = [
        ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
        "-i", str(item.src),
        "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-map_metadata", "-1",
        str(tmp),
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, errors="replace")
    if proc.returncode != 0 or not tmp.is_file():
        tail = (proc.stderr or "").strip().splitlines()[-1:] or ["ffmpeg 返回非零"]
        safe_unlink(tmp)
        return Result(item, "error", detail=tail[0][:200])

    try:
        with wave.open(str(tmp), "rb") as w:
            rate = w.getframerate()
            total = w.getnframes()
            raw = w.readframes(total)
    except (wave.Error, EOFError) as exc:
        safe_unlink(tmp)
        return Result(item, "error", detail=f"解码输出不是合法 WAV：{exc}")

    samples = array.array("h")
    samples.frombytes(raw)
    if sys.byteorder == "big":
        samples.byteswap()

    frame_len = max(1, rate // 100)              # 10ms 一帧
    keep = int(HEAD_KEEP * rate), int(TAIL_KEEP * rate)
    first, last, longest_gap = _speech_bounds(samples, frame_len, rate)

    if first is None:
        safe_unlink(tmp)
        return Result(item, "reject_silence", duration=total / rate, num_samples=total,
                      detail="整段低于 -40 dBFS")

    if longest_gap > INTERNAL_SILENCE_MAX:
        safe_unlink(tmp)
        return Result(item, "reject_silence", duration=total / rate, num_samples=total,
                      detail=f"段内静音 {longest_gap:.2f}s")

    start = max(0, first * frame_len - keep[0])
    end = min(len(samples), (last + 1) * frame_len + keep[1])
    trimmed = samples[start:end]
    duration = len(trimmed) / rate

    if not (DUR_MIN - DUR_TOL <= duration <= DUR_MAX + DUR_TOL):
        safe_unlink(tmp)
        return Result(item, "reject_duration", duration=duration, num_samples=len(trimmed))

    with wave.open(str(dst), "wb") as out:
        out.setnchannels(1)
        out.setsampwidth(2)
        out.setframerate(rate)
        out.writeframes(trimmed.tobytes())
    safe_unlink(tmp)

    digest = hashlib.sha256(dst.read_bytes()).hexdigest()
    return Result(item, "ok", duration=duration, num_samples=len(trimmed), wav=dst, sha256=digest)


def _speech_bounds(samples: "array.array", frame_len: int, rate: int) -> tuple[int | None, int, float]:
    """返回 (首个语音帧, 末个语音帧, 语音区间内最长静音秒数)。阈值 -40 dBFS。"""
    threshold = 32768 * (10 ** (float(SILENCE_DB.rstrip("dB")) / 20))
    flags: list[bool] = []
    for i in range(0, len(samples), frame_len):
        chunk = samples[i:i + frame_len]
        if not chunk:
            continue
        energy = math.sqrt(sum(v * v for v in chunk) / len(chunk))
        flags.append(energy >= threshold)

    speech = [i for i, ok in enumerate(flags) if ok]
    if not speech:
        return None, 0, 0.0
    first, last = speech[0], speech[-1]
    longest, run = 0, 0
    for ok in flags[first:last + 1]:
        if ok:
            run = 0
        else:
            run += 1
            longest = max(longest, run)
    return first, last, longest * frame_len / rate


def dedup(results: list[Result]) -> list[Result]:
    """同一语料内同一句子只保留一条：按 (corpus, sentence_id) 取 rel_src 升序第一条。"""
    seen: set[tuple[str, str]] = set()
    kept: list[Result] = []
    for r in sorted(results, key=lambda x: (x.item.corpus, x.item.sentence_id, x.item.rel_src)):
        key = (r.item.corpus, r.item.sentence_id)
        if key in seen:
            if r.wav and r.wav.exists():
                safe_unlink(r.wav)
            continue
        seen.add(key)
        kept.append(r)
    return kept


def sample(kept: list[Result], quotas: dict[str, list[tuple[str, int]]], seed: int) -> list[Result]:
    picked: list[Result] = []
    for lang, pairs in quotas.items():
        for corpus, n in pairs:
            pool = sorted((r for r in kept if r.item.corpus == corpus), key=lambda r: r.item.rel_src)
            if len(pool) < n:
                print(f"[WARN] {corpus} 可用 {len(pool)} 条，少于配额 {n} 条", file=sys.stderr)
            rng = random.Random(f"{seed}:{corpus}")   # 与语种/语料绑定，增删其他语料不影响本语料抽样
            picked.extend(rng.sample(pool, min(n, len(pool))))
    return picked


def write_manifest(path: Path, picked: list[Result], seed: int, date: str, ffmpeg: str,
                   wav_root: Path, voice: Path, repo: Path) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    version = subprocess.run([ffmpeg, "-version"], capture_output=True, text=True).stdout.splitlines()[:1]
    with path.open("w", encoding="utf-8", newline="") as f:
        f.write(f"# seed={seed}\n")
        f.write(f"# date={date}\n")
        f.write(f"# ffmpeg={' '.join(version)}\n")
        f.write(f"# wav_root={wav_root.as_posix()}\n")
        f.write(f"# voice_data={voice.as_posix()}\n")
        f.write("sample_id\tcorpus\tlang\tsentence_id\tsource_rel_path\twav_rel_path\t"
                "duration_s\tnum_samples\ttranscript\tsha256\n")
        for r in sorted(picked, key=lambda x: (x.item.lang, x.item.corpus, x.item.sentence_id)):
            sid = re.sub(r"[^0-9A-Za-z_.-]+", "_", f"{r.item.lang}-{r.item.corpus}-{r.item.sentence_id}")
            f.write("\t".join([
                sid, r.item.corpus, r.item.lang, r.item.sentence_id,
                r.item.rel_src, r.wav.relative_to(repo).as_posix(),
                f"{r.duration:.3f}", str(r.num_samples),
                r.item.transcript.replace("\t", " "), r.sha256,
            ]) + "\n")


def main() -> int:
    ap = argparse.ArgumentParser(description="语料转码、筛选、分层抽样并输出冻结清单")
    ap.add_argument("--voice-data", default="voiceData")
    ap.add_argument("--out", default="artifacts/eval")
    ap.add_argument("--date", default=DATE_DEFAULT)
    ap.add_argument("--seed", type=int, default=SEED_DEFAULT)
    ap.add_argument("--per-lang", type=int, default=50, help="每个语种抽多少条（默认 50）")
    ap.add_argument("--corpora", default="aishell,fleurs_cn,fleurs_en,librispeech")
    ap.add_argument("--jobs", type=int, default=min(8, os.cpu_count() or 4))
    ap.add_argument("--limit", type=int, default=0, help="调试用：只处理前 N 条")
    ap.add_argument("--ffmpeg", default=None)
    args = ap.parse_args()

    repo = Path(__file__).resolve().parents[1]
    voice = (repo / args.voice_data).resolve()
    out = (repo / args.out).resolve()
    wav_root = out / "wav16k"
    if not voice.is_dir():
        die(f"语料目录不存在：{voice}")

    ffmpeg = find_ffmpeg(args.ffmpeg)
    print(f"[INFO] ffmpeg = {ffmpeg}")
    print(f"[INFO] voice  = {voice}")
    print(f"[INFO] out    = {out}")

    corpora = {c.strip() for c in args.corpora.split(",") if c.strip()}
    unknown = corpora - set(LANG_OF)
    if unknown:
        die(f"未知语料：{', '.join(sorted(unknown))}")

    quota_scale = args.per_lang / 50
    quotas = {lang: [(c, max(1, round(n * quota_scale))) for c, n in pairs]
              for lang, pairs in QUOTAS.items()}
    quotas = {lang: [(c, n) for c, n in pairs if c in corpora] for lang, pairs in quotas.items()}

    items = inventory(voice, corpora)
    if args.limit:
        items = items[: args.limit]
    stats = {c: CorpusStat(discovered=sum(1 for i in items if i.corpus == c))
             for c in sorted({i.corpus for i in items})}
    print(f"[INFO] 待处理 {len(items)} 条：" +
          ", ".join(f"{c}={s.discovered}" for c, s in stats.items()))
    if not items:
        die("没有可处理的条目，请检查 voiceData 是否已解压")

    def work(idx_item: tuple[int, Item]) -> tuple[int, Result]:
        idx, item = idx_item
        if idx % 500 == 0:
            print(f"[PROGRESS] {idx}/{len(items)}", flush=True)
        # 同一句子可能有多条录音，输出名必须带原始文件名，否则并发写同一路径
        stem = item.src.stem
        name = item.sentence_id if stem == item.sentence_id else f"{item.sentence_id}-{stem}"
        dst = wav_root / item.corpus / f"{name}.wav"
        try:
            return idx, transcode(ffmpeg, item, dst)
        except Exception as exc:  # 单条异常不得中断整批
            return idx, Result(item, "error", detail=f"{type(exc).__name__}: {exc}"[:200])

    started = time.perf_counter()
    results: list[Result] = []
    with ThreadPoolExecutor(max_workers=args.jobs) as pool:
        for _, res in pool.map(work, enumerate(items)):
            results.append(res)
            st = stats[res.item.corpus]
            st.transcoded += 1
            if res.status == "ok":
                pass
            elif res.status == "reject_duration":
                st.reject_duration += 1
            elif res.status == "reject_silence":
                st.reject_silence += 1
            else:
                st.errors += 1
                if len(st.error_samples) < 3:
                    st.error_samples.append(f"{res.item.rel_src}: {res.detail}")
            if res.status != "ok" and res.wav and res.wav.exists():
                safe_unlink(res.wav)
    elapsed = time.perf_counter() - started

    ok = [r for r in results if r.status == "ok"]
    kept = dedup(ok)
    for r in kept:
        stats[r.item.corpus].dedup += 1
    picked = sample(kept, quotas, args.seed)
    for r in picked:
        st = stats[r.item.corpus]
        st.sampled += 1
        st.sampled_hours += r.duration / 3600

    manifest = out / f"manifest-{args.date}.tsv"
    write_manifest(manifest, picked, args.seed, args.date, ffmpeg, wav_root, voice, repo)

    summary = out / f"summary-{args.date}.tsv"
    with summary.open("w", encoding="utf-8", newline="") as f:
        f.write("corpus\tdiscovered\ttranscoded\treject_duration\treject_silence\terrors\t"
                "dedup_kept\tsampled\tsampled_hours\n")
        for c in sorted(stats):
            s = stats[c]
            f.write(f"{c}\t{s.discovered}\t{s.transcoded}\t{s.reject_duration}\t"
                    f"{s.reject_silence}\t{s.errors}\t{s.dedup}\t{s.sampled}\t"
                    f"{s.sampled_hours:.2f}\n")

    print(f"\n[DONE] 用时 {elapsed:.1f}s，jobs={args.jobs}")
    for c in sorted(stats):
        s = stats[c]
        print(f"  {c}: 发现 {s.discovered} → 转码 {s.transcoded} → 时长淘汰 {s.reject_duration}"
              f" → 静音淘汰 {s.reject_silence} → 错误 {s.errors} → 去重保留 {s.dedup}"
              f" → 抽样 {s.sampled}（{s.sampled_hours:.2f}h）")
        for e in s.error_samples:
            print(f"    [ERROR] {e}")
    print(f"  清单：{manifest}")
    print(f"  汇总：{summary}")

    if args.limit:
        print("[WARN] --limit 仅用于试跑，本次清单不是冻结清单")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
