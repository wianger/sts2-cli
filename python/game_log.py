"""Log every command and response of a run as JSON lines in logs/."""

from __future__ import annotations

import json
import time
from datetime import datetime
from pathlib import Path

LOG_DIR = Path(__file__).resolve().parents[1] / "logs"
RETENTION_DAYS = 7


class GameLogger:
    def __init__(self, character: str, seed: str):
        LOG_DIR.mkdir(exist_ok=True)
        cutoff = time.time() - RETENTION_DAYS * 86400
        for old in (*LOG_DIR.glob("*.jsonl"), *LOG_DIR.glob("*.stderr.log")):
            if old.stat().st_mtime < cutoff:
                old.unlink(missing_ok=True)
        name = f"{datetime.now():%Y%m%d_%H%M%S}_{character}_{seed}.jsonl".replace("/", "_")
        self.path = LOG_DIR / name
        self._file = open(self.path, "w", encoding="utf-8", buffering=1)

    def write(self, kind: str, data: dict) -> None:
        entry = {"ts": datetime.now().isoformat(), "type": kind, "data": data}
        self._file.write(json.dumps(entry, ensure_ascii=False) + "\n")

    def close(self) -> None:
        self._file.close()
