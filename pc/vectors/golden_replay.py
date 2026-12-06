#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""golden 回放脚本：对照 vectors/golden.json 验证帧格式/握手/控制 JSON 三类向量。

用法：python vectors/golden_replay.py   （全部通过 exit 0；任何失败 exit 1 并逐条列出）

framing 断言：[4B len][1B type][8B pts] 头解析与文档 docs/protocol.md §2 一致；
             非法帧（len<9）必须拒绝。
handshake 断言：五通道握手串与 §1 表一致。
control 断言：JSON 可解析、kind 对应字段存在（command→cmd+id，event→event，ack→ack+ok）。
"""

import json
import struct
import sys
from pathlib import Path

VECTORS = Path(__file__).resolve().parent.parent / "vectors" / "golden.json"
MAX_FRAME = 8 * 1024 * 1024

failures: list[str] = []
passed = 0


def check(cond: bool, msg: str) -> None:
    global passed
    if cond:
        passed += 1
    else:
        failures.append(msg)


def parse_frame(data: bytes):
    """按 docs/protocol.md §2 解析；返回 (total, type, pts, payload)；非法抛 ValueError。"""
    if len(data) < 13:
        raise ValueError(f"帧短于 13B 头（{len(data)}B）")
    total = struct.unpack(">I", data[0:4])[0]
    ftype = data[4]
    pts = struct.unpack(">Q", data[5:13])[0]
    if total < 9 or total > MAX_FRAME:
        raise ValueError(f"非法帧长 {total}")
    if len(data) != total:
        # 向量允许短于帧体（只验头），但 total 必须与向量声明一致——由调用方断言
        pass
    payload = data[13:]
    return total, ftype, pts, payload


def main() -> int:
    vectors = json.loads(VECTORS.read_text(encoding="utf-8"))

    # ---- framing ----
    for v in vectors.get("framing", []):
        name = v["name"]
        data = bytes.fromhex(v["hex"])
        should_parse = v["expect_parse_ok"]
        try:
            total, ftype, pts, payload = parse_frame(data)
            if not should_parse:
                check(False, f"[framing/{name}] 非法帧被接受（len={total}）")
                continue
            check(total == v["expect_len"], f"[framing/{name}] len {total} != {v['expect_len']}")
            check(ftype == v["expect_type"], f"[framing/{name}] type {ftype} != {v['expect_type']}")
            check(pts == v["expect_pts"], f"[framing/{name}] pts {pts} != {v['expect_pts']}")
            tail = v.get("payload_hex_tail", "")
            if tail:
                check(payload.hex().endswith(tail.lower()), f"[framing/{name}] 载荷尾部不匹配")
            # C# MergeClient 解析行为同构：total-9=载荷长度
        except ValueError as e:
            if should_parse:
                check(False, f"[framing/{name}] 应可解析但被拒: {e}")
            else:
                check(True, "")

    # ---- handshake ----
    expected_hs = {"merge-audio": ("PhoneLink1", "PhoneLink2"), "merge-video": ("PhoneLink1", "PhoneLink2"),
                   "control": ("PhoneLink3", "PhoneLink4"), "speaker": ("PhoneLink5", "PhoneLink6"),
                   "screen": ("PhoneLink7", "PhoneLink8")}
    for v in vectors.get("handshake", []):
        want = expected_hs.get(v["name"])
        check(
            want is not None and v["out"] == want[0] and v["reply"] == want[1],
            f"[handshake/{v['name']}] 握手串不符（期望 {want}，实得 {v['out']}→{v['reply']}）",
        )

    # ---- control ----
    for v in vectors.get("control", []):
        name = v["name"]
        try:
            obj = json.loads(v["line"])
        except json.JSONDecodeError as e:
            check(False, f"[control/{name}] JSON 不可解析: {e}")
            continue
        kind = v["kind"]
        if kind == "command":
            check("cmd" in obj and "id" in obj, f"[control/{name}] 命令缺 cmd/id")
            check(obj.get("id") == v.get("expect_id"), f"[control/{name}] id 不符")
        elif kind == "event":
            ev = v.get("expect_event")
            # hello 以 "hello" 键存在为标识（无 event 字段）
            if ev == "hello":
                check("hello" in obj, f"[control/{name}] 缺 hello 键")
            else:
                check(obj.get("event") == ev, f"[control/{name}] event 不符")
        elif kind == "ack":
            check("ack" in obj and "ok" in obj, f"[control/{name}] ack 缺字段")
            check(obj.get("ack") == v.get("expect_id"), f"[control/{name}] ack id 不符")
        # 字段级断言（抽样覆盖关键契约）
        if name == "event-health":
            check(isinstance(obj.get("thermal"), int), f"[control/{name}] thermal 应为 int")
        elif name == "user-screen-off":
            check(obj.get("screen") is False, f"[control/{name}] screen 应为 false")
        elif name in ("cmd-cam-param-fps", "cmd-cam-param-aec"):
            check(obj.get("key") in ("fps", "aec") and isinstance(obj.get("value"), str),
                  f"[control/{name}] cam.param key/value 缺失")
        elif name == "cmd-sync":
            check("speaker" in obj and "lens" in obj, f"[control/{name}] sync 缺 speaker/lens")
        if kind == "command" and obj.get("cmd") == "record.set":
            print(f"  [warn] {name}: record.set 已废弃（向量保留作废弃回归）")

    print(f"golden replay: {passed} 项通过，{len(failures)} 项失败")
    for f in failures:
        print(f"  FAIL {f}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
