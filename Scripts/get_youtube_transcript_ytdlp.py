#!/usr/bin/env python3
"""
YouTube Transcript Fetcher using yt-dlp (android/ios Innertube + web fallback,
manual + auto subs, json3 + vtt parsing) with youtube-transcript-api fallback.
"""

import glob
import html
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time

_VIDEO_ID_RE = re.compile(r"^[A-Za-z0-9_-]{11}$")
TOTAL_YTDLP_BUDGET = 45.0


def _parse_json3(path: str) -> str:
    with open(path, "r", encoding="utf-8") as f:
        subtitle_data = json.load(f)
    parts = []
    for event in subtitle_data.get("events", []):
        for seg in event.get("segs", []):
            txt = seg.get("utf8", "").replace("\n", " ").strip()
            if txt:
                parts.append(txt)
    return re.sub(r"\s+", " ", " ".join(parts)).strip()


def _parse_vtt(path: str) -> str:
    with open(path, "r", encoding="utf-8", errors="ignore") as f:
        raw = f.read()
    lines = []
    seen_last = ""
    for line in raw.splitlines():
        s = line.strip()
        if (
            not s
            or s.startswith("WEBVTT")
            or s.startswith("Kind:")
            or s.startswith("Language:")
            or "-->" in s
            or s.isdigit()
        ):
            continue
        s = re.sub(r"<[^>]+>", "", s)
        s = html.unescape(s).strip()
        if s and s != seen_last:
            lines.append(s)
            seen_last = s
    return re.sub(r"\s+", " ", " ".join(lines)).strip()


def _extract_from_tmpdir(tmpdir: str, video_id: str) -> str:
    for ext, parser in (("json3", _parse_json3), ("vtt", _parse_vtt)):
        matches = sorted(glob.glob(os.path.join(glob.escape(tmpdir), f"{glob.escape(video_id)}*.{ext}")))
        for m in matches:
            try:
                text = parser(m)
                if len(text) > 20:
                    return text
            except Exception:
                continue
    return ""


def _run_ytdlp_attempt(
    video_id: str,
    video_url: str,
    player_clients: str | None,
    cookies_src: str | None,
    timeout: float = 45,
) -> tuple[str, str]:
    with tempfile.TemporaryDirectory(prefix="feenqr_yt_") as tmpdir:
        cmd = [
            "yt-dlp",
            "--no-warnings",
            "--skip-download",
            "--ignore-no-formats-error",
            "--write-sub",
            "--write-auto-sub",
            "--sub-lang",
            "en,en-orig,en-US,en-GB,en.*",
            "--sub-format",
            "json3/vtt/best",
            "--js-runtimes",
            "deno",
            "--output",
            "%(id)s",
        ]
        if player_clients:
            cmd.extend(["--extractor-args", f"youtube:player_client={player_clients}"])
        # Copy cookies to temp dir so yt-dlp never corrupts the source cookie file in-place
        if cookies_src and os.path.exists(cookies_src) and os.path.getsize(cookies_src) > 50:
            tmp_cookies = os.path.join(tmpdir, "cookies.txt")
            shutil.copy2(cookies_src, tmp_cookies)
            cmd.extend(["--cookies", tmp_cookies])

        cmd.append(video_url)

        stderr = ""
        try:
            res = subprocess.run(cmd, capture_output=True, text=True, cwd=tmpdir, timeout=max(1, timeout))
            stderr = (res.stderr or "") + "\n" + (res.stdout or "")
        except Exception as e:
            stderr = str(e)

        text = _extract_from_tmpdir(tmpdir, video_id)
        return text, stderr


def _try_transcript_api(video_id: str):
    try:
        from youtube_transcript_api import YouTubeTranscriptApi

        api = YouTubeTranscriptApi()
        if hasattr(api, "fetch"):
            fetched = api.fetch(video_id, languages=["en", "en-US", "en-GB"])
            full_text = " ".join(
                getattr(snippet, "text", "").strip()
                for snippet in fetched
                if getattr(snippet, "text", "").strip()
            )
        else:
            fetched = YouTubeTranscriptApi.get_transcript(video_id, languages=["en", "en-US", "en-GB"])
            full_text = " ".join(
                item.get("text", "").strip()
                for item in fetched
                if item.get("text", "").strip()
            )
        return full_text, ""
    except Exception as e:
        return "", str(e)


def _ok(video_id: str, text: str) -> dict:
    return {
        "success": True,
        "video_id": video_id,
        "language": "English",
        "language_code": "en",
        "is_generated": True,
        "transcript": text,
        "length": len(text),
    }


def get_transcript(video_id: str) -> dict:
    if not isinstance(video_id, str) or not _VIDEO_ID_RE.match(video_id):
        return {"success": False, "error": "Invalid video id", "video_id": str(video_id)[:32]}
    video_url = f"https://www.youtube.com/watch?v={video_id}"
    script_dir = os.path.dirname(os.path.abspath(__file__))
    cookies_file = os.path.join(script_dir, "youtube_cookies.txt")
    user_cookies = os.path.expanduser("~/.config/yt-dlp/cookies.txt")
    active_cookies = (
        cookies_file
        if os.path.exists(cookies_file) and os.path.getsize(cookies_file) > 50
        else (user_cookies if os.path.exists(user_cookies) else None)
    )

    # Attempt 1: Android + iOS Innertube clients WITHOUT cookies (bypasses web HTTP 429 on VPN IPs)
    # Attempt 2: yt-dlp default client (tv_downgraded etc.) WITH cookies (works on cloud IPs without PO token)
    attempts: list[tuple[str | None, str | None]] = [
        ("android,ios", None),
        (None, active_cookies),
        ("android,ios,web", active_cookies),
        ("tv_embedded,web", active_cookies),
    ]

    # Attempt youtube-transcript-api first (fast, no subprocess)
    text, api_err = _try_transcript_api(video_id)
    if text:
        return _ok(video_id, text)
    last_stderr = api_err

    deadline = time.monotonic() + TOTAL_YTDLP_BUDGET
    for clients, cookies in attempts:
        remaining = deadline - time.monotonic()
        if remaining <= 1:
            break
        text, stderr = _run_ytdlp_attempt(video_id, video_url, clients, cookies, remaining)
        if text:
            return _ok(video_id, text)
        if stderr:
            last_stderr = stderr

    err_msg = "Could not download subtitles with yt-dlp"
    if "Sign in to confirm" in last_stderr or "IpBlocked" in last_stderr or "429" in last_stderr:
        err_msg = "YouTube rate-limited this IP or requested login cookies — run ./Scripts/refresh_youtube_cookies.sh to refresh Scripts/youtube_cookies.txt"

    return {
        "success": False,
        "error": err_msg,
        "video_id": video_id,
    }


def main():
    if len(sys.argv) != 2:
        print(json.dumps({"success": False, "error": "Usage: get_youtube_transcript_ytdlp.py VIDEO_ID"}))
        sys.exit(1)

    result = get_transcript(sys.argv[1])
    print(json.dumps(result))


if __name__ == "__main__":
    main()
