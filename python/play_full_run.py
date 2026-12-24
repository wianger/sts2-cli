#!/usr/bin/env python3
"""
Play complete runs with a simple agent, to check that the engine never crashes or stalls.

Usage:
  python3 play_full_run.py 5
  python3 play_full_run.py 3 Silent
"""

from __future__ import annotations

import argparse
import json
import random
import sys

from agent import next_action
from engine import CHARACTERS, Engine, ensure_setup
from game_log import GameLogger

MAX_STEPS = 2000
MAX_REPEATS = 20  # identical states in a row before the run counts as stuck


def play_run(seed: str, character: str = "Ironclad", log: bool = True) -> dict:
    """Play one run. The result has "completed" only if it reached victory or defeat."""
    rng = random.Random(seed)
    result = {"seed": seed}
    engine = None
    steps = repeats = 0
    try:
        engine = Engine(GameLogger(character, seed) if log else None, timeout=30)
        state = engine.send("start_run", character=character, seed=seed)
        while True:
            if state["type"] == "error":
                raise RuntimeError(state["message"])
            context = state.get("context") or {}
            result.update(steps=steps, act=context.get("act"), floor=context.get("floor"))
            if state["decision"] == "game_over":
                return {**result, "completed": True, "victory": state["victory"]}
            if steps == MAX_STEPS:
                raise RuntimeError(f"No end after {MAX_STEPS} steps")
            action, args = next_action(state, rng)
            print(f"  {steps:4} {state['decision']:14} hp={state['player']['hp']:<4} {action} {json.dumps(args)}")
            previous, state = state, engine.act(action, **args)
            steps += 1
            repeats = repeats + 1 if state == previous else 0
            if repeats == MAX_REPEATS:
                raise RuntimeError("Stuck: the state no longer changes")
    except Exception as error:
        print(f"  ERROR after {steps} steps: {error}")
        return {**result, "error": str(error)}
    finally:
        if engine:
            engine.close()


def main() -> int:
    parser = argparse.ArgumentParser(description="Play complete runs with a simple agent.")
    parser.add_argument("num_runs", type=int, help="number of runs")
    parser.add_argument("character", nargs="?", default="Ironclad", choices=CHARACTERS)
    args = parser.parse_args()
    if args.num_runs <= 0:
        parser.error("num_runs must be positive")

    ensure_setup()
    results = []
    for i in range(1, args.num_runs + 1):
        print(f"--- Run {i}/{args.num_runs}: {args.character}, seed run_{i} ---")
        results.append(play_run(f"run_{i}", args.character))

    print("SUMMARY")
    for i, r in enumerate(results, 1):
        status = "ERROR" if not r.get("completed") else "WIN" if r["victory"] else "LOSS"
        print(f"  Run {i}: {status} | steps={r.get('steps')} act={r.get('act')} floor={r.get('floor')} "
              f"{r.get('error', '')}")
    completed = sum(bool(r.get("completed")) for r in results)
    print(f"Wins: {sum(bool(r.get('victory')) for r in results)}/{args.num_runs}, "
          f"Completed: {completed}/{args.num_runs}")
    return 0 if completed == args.num_runs else 1


if __name__ == "__main__":
    sys.exit(main())
