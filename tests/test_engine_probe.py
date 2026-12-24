"""Look inside the engine from a separate process: stalled turns and memory, without test hooks in the API."""
import json
import subprocess
from pathlib import Path

import pytest
from engine import find_dotnet

ROOT = Path(__file__).resolve().parents[1]
DOTNET = find_dotnet()
PROBE = ROOT / "tests" / "EngineProbe" / "EngineProbe.csproj"


@pytest.fixture(scope="module")
def engine_probe():
    built = subprocess.run(
        [DOTNET, "build", str(PROBE), "--ignore-failed-sources", "-p:NuGetAudit=false"],
        capture_output=True, text=True, timeout=120,
    )
    assert built.returncode == 0, built.stdout + built.stderr

    def run(scenario):
        result = subprocess.run(
            [DOTNET, str(PROBE.parent / "bin/Debug/net10.0/EngineProbe.dll"), str(ROOT), scenario],
            capture_output=True, text=True, cwd=ROOT, timeout=30,
        )
        assert result.returncode == 0, result.stdout + result.stderr
        return json.loads(next(line for line in reversed(result.stdout.splitlines()) if line.startswith("{")))

    return run


def test_stalled_turn_reports_live_hp_and_recovers_without_replaying_action(engine_probe):
    result = engine_probe("stall")
    assert result["isDead"] is False
    for action in ("timeout", "retry", "leave", "play"):
        response = result[action]
        assert response["type"] == "error", response
        assert response["error_code"] == "combat_turn_timeout"
        assert response["player"]["hp"] == result["actualHp"]
        assert response["round"] == 3
        assert response["combat_in_progress"] is True
        assert "victory" not in response
        assert "decision" not in response

    # The first retry after recovery exports the resumed state instead of ending it.
    assert result["recovered"]["decision"] == "combat_play"
    assert result["recovered"]["round"] == 3
    assert result["recovered"]["player"]["hp"] == result["actualHp"]
    assert result["nextTurn"]["decision"] == "combat_play"
    assert result["nextTurn"]["round"] == 4


def test_real_death_still_returns_game_over(engine_probe):
    response = engine_probe("death")["result"]
    assert response["decision"] == "game_over"
    assert response["victory"] is False
    assert response["player"]["hp"] == 0


def test_finished_runs_leave_no_recorded_writes(engine_probe):
    first, second, third = engine_probe("memory")["writes"]
    assert 0 < second == third
