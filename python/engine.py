"""The headless engine as a subprocess: setup, the JSON protocol, and official game terms."""

from __future__ import annotations

import json
import os
import queue
import shutil
import subprocess
import sys
import threading
from functools import cache

from game_log import GameLogger

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PROJECT = os.path.join(ROOT, "src", "Sts2Headless", "Sts2Headless.csproj")
ENGINE_DLL = os.path.join(ROOT, "src", "Sts2Headless", "bin", "Debug", "net10.0", "Sts2Headless.dll")
LIB_DIR = os.path.join(ROOT, "lib")
SAVE_DIR = os.path.join(ROOT, "saves")
CHARACTERS = ["Ironclad", "Silent", "Defect", "Regent", "Necrobinder", "Fool"]
MAX_ASCENSION = 10

LANG = "zh"  # "en" or "zh"; set with set_lang


def set_lang(lang: str) -> None:
    global LANG
    LANG = lang


def t(en: str, zh: str) -> str:
    """Pick the text for the display language."""
    return zh if LANG == "zh" else en


@cache
def _table(lang: str, name: str) -> dict:
    folder = "localization_zhs" if lang == "zh" else "localization_eng"
    with open(os.path.join(ROOT, folder, f"{name}.json"), encoding="utf-8") as f:
        return json.load(f)


def term(table: str, key: str, fallback: str = "?") -> str:
    """An official game term in the display language."""
    return _table(LANG, table).get(key, fallback)


def find_dotnet() -> str | None:
    for folder in ("~/.dotnet-arm64", "~/.dotnet"):
        path = os.path.join(os.path.expanduser(folder), "dotnet")
        if os.path.isfile(path):
            return path
    return shutil.which("dotnet")


def ensure_setup() -> str:
    """Copy the game files and build if needed. Returns the dotnet executable."""
    dotnet = find_dotnet()
    if not dotnet:
        sys.exit(t("Install the .NET 10 SDK first: https://dotnet.microsoft.com/download",
                   "请先安装 .NET 10 SDK：https://dotnet.microsoft.com/download"))
    dlls = [os.path.join(LIB_DIR, name) for name in ("sts2.dll", "Sentry.Godot.dll")]
    texts = [os.path.join(ROOT, f"localization_{lang}", "gameplay_ui.json") for lang in ("eng", "zhs")]
    if not all(map(os.path.isfile, dlls + texts)):
        print(t("Game files are missing, running setup.sh...", "缺少游戏文件，正在运行 setup.sh……"))
        if subprocess.run(["bash", os.path.join(ROOT, "setup.sh")], cwd=ROOT).returncode:
            sys.exit(t("Setup failed. If the game was not found, run: ./setup.sh /path/to/game",
                       "安装失败。如果没有找到游戏，请运行：./setup.sh /游戏目录"))
    if not os.path.isfile(ENGINE_DLL) or os.path.getmtime(dlls[0]) > os.path.getmtime(ENGINE_DLL):
        print(t("Building...", "正在编译……"))
        build = subprocess.run([dotnet, "build", PROJECT], capture_output=True, text=True)
        if build.returncode:
            sys.exit(build.stdout + build.stderr)
    return dotnet


class EngineError(RuntimeError):
    """The engine process ended or stopped answering."""


class Engine:
    """One engine process. Every command gets exactly one JSON response."""

    def __init__(self, logger: GameLogger | None = None, timeout: float = 60):
        self.logger = logger
        self.timeout = timeout
        # Never leave stderr on an unread pipe: the engine blocks once its buffer is full.
        self._stderr = open(f"{logger.path}.stderr.log", "w") if logger else subprocess.DEVNULL
        self.proc = subprocess.Popen(
            [find_dotnet() or "dotnet", ENGINE_DLL],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self._stderr,
            text=True, encoding="utf-8", bufsize=1,
        )
        self._lines: queue.Queue[str | None] = queue.Queue()
        threading.Thread(target=self._collect, daemon=True).start()
        self._read()  # the "ready" message

    def _collect(self) -> None:
        for line in self.proc.stdout:
            if line.startswith("{"):
                self._lines.put(line)
        self._lines.put(None)

    def _read(self) -> dict:
        try:
            line = self._lines.get(timeout=self.timeout)
        except queue.Empty:
            raise EngineError(f"The engine did not answer within {self.timeout:g} seconds") from None
        if line is None:
            raise EngineError("The engine process ended")
        return json.loads(line)

    def send(self, cmd: str, **fields) -> dict:
        message = {"cmd": cmd, **fields}
        if self.logger:
            self.logger.write("action", message)
        try:
            self.proc.stdin.write(json.dumps(message) + "\n")
            self.proc.stdin.flush()
        except (OSError, ValueError):
            raise EngineError("The engine process ended") from None
        response = self._read()
        if self.logger:
            self.logger.write("state", response)
        return response

    def act(self, action: str, **args) -> dict:
        return self.send("action", action=action, args=args)

    def close(self) -> None:
        self.proc.terminate()
        try:
            self.proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait()
        if self.logger:
            self.logger.close()
        if self._stderr is not subprocess.DEVNULL:
            self._stderr.close()
